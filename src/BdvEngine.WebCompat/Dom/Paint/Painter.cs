using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;
using BdvEngine.Dom.Typography;

namespace BdvEngine.Dom.Paint;

using Geometry = BdvEngine.Dom.Layout.Geometry;
using Gradient = BdvEngine.Dom.Css.Gradient;

/// <summary>
/// Paints the layout tree into the HUD pass (CSS 2.1 Appendix E order): stacking contexts (negative z, block backgrounds,
/// inline content with atomic inline-blocks / flex / grid items, outlines, positioned z = 0 / auto in tree order, positive z),
/// overflow clips by containing block, transforms as paint layers, opacity and colour filters folded into instances.
/// Rects snap to device pixels in their layer like Chrome. The same traversal records the hit-test list.
/// </summary>
internal static partial class Painter
{
    private static float _dpr = 1;
    private static float _fbW, _fbH;
    private static Element? _propagatedBg;

    /// <summary>A paint unit: a stacking context (Real) or a positioned box painted as one (CSS 2.1 Appendix E). Its output
    /// is cached as a range of the display list and copied while nothing inside changed.</summary>
    private sealed class SC
    {
        public LayoutBox Box = null!;
        public bool Real;
        public List<SC>? Neg, Zero, Pos;
        public bool ListsBuilt;
        public int CacheGen = -1, Start, Count, HitStart, HitCount;
        /// <summary>[perf-dom] A layer whose opacity was folded into its single primitive: that primitive's alpha before the fold
        /// (−2: nothing to draw; −1: not folded).</summary>
        public float FoldAlpha = -1;
        /// <summary>[scroll] The frame its range was last walked / copied.</summary>
        public int WalkGen = -1, CopyGen = -1;
    }

    // ── retained display list ────────────────────────────────────────────────────

    private static DisplayList _cur = new(), _prev = new();
    private static int _frame, _prevGen = -1;
    private static bool _dirty = true, _full = true, _fullBuild;
    private static int _glyphGen = -1, _lutGen = -1;
    private static float _lastFbW, _lastFbH, _lastDpr;
    private static SC? _root;
    private static readonly Dictionary<LayoutBox, (Canvas2D canvas, int version)> _liveCanvases = new();
    private static LayoutBox? _caretBox;
    private static long _caretPhase = -1;
    private static int _submittedVersion = -1;

    /// <summary>Debug / gates: repaint every unit every frame (env BDV_DOM_FULLPAINT=1) — to compare against the incremental path.</summary>
    internal static bool DebugFullRepaint = Environment.GetEnvironmentVariable("BDV_DOM_FULLPAINT") == "1";
    private static readonly bool _atlasGamma = Environment.GetEnvironmentVariable("BDV_ATLAS_GAMMA") == "1";

    /// <summary>The display list being built (or the last one built).</summary>
    internal static DisplayList Building => _cur;

    /// <summary>Box <paramref name="b"/>'s painting (or layout) changed: its paint unit is redrawn on the next frame.</summary>
    internal static void Invalidate(LayoutBox? b)
    {
        if (b == null)
            return;
        _dirty = true;
        b.PaintDirty = true;
        for (var p = b.Parent; p != null && !p.SubtreePaintDirty; p = p.Parent)
            p.SubtreePaintDirty = true;
    }

    /// <summary>The paint-order structure under <paramref name="b"/> changed (boxes added / removed, positioning, z-index,
    /// stacking-context properties): the enclosing stacking context rebuilds its lists.</summary>
    internal static void StructureChanged(LayoutBox? b)
    {
        if (b == null)
            return;
        b.StructureDirty = true;
        Invalidate(b);
    }

    /// <summary>Repaint everything on the next frame (viewport / DPR change, atlas reset).</summary>
    internal static void InvalidateAll()
    {
        _full = true;
        _dirty = true;
        _fullWhy = "invalidate all";
    }
    private static string _fullWhy = "first";

    // diagnostics: BDV_DOM_DUMPSEL="selector@frame" — the box, style and paint instances of an element at that frame
    private static readonly string? _dumpSel = Environment.GetEnvironmentVariable("BDV_DOM_DUMPSEL") is { } ds && ds.Contains('@') ? ds[..ds.LastIndexOf('@')] : null;
    private static readonly int _dumpFrame = Environment.GetEnvironmentVariable("BDV_DOM_DUMPSEL") is { } df && df.Contains('@') ? int.Parse(df[(df.LastIndexOf('@') + 1)..]) : -1;
    private static readonly int _dumpTail = int.TryParse(Environment.GetEnvironmentVariable("BDV_DOM_DUMPTAIL"), out int dtf) ? dtf : -1;
    private static void DumpSel()
    {
        foreach (var el in DOM.document.querySelectorAll(_dumpSel!))
        {
            if (el is not Element e)
                continue;
            var b = e._box;
            if (b == null)
            {
                Console.WriteLine($"[dumpsel] {_dumpSel}: no box");
                continue;
            }
            var cs = b.Style;
            Console.WriteLine($"[dumpsel] {_dumpSel} box {b.X},{b.Y} {b.W}x{b.H} kind {b.Kind} bg {cs.BackgroundColor} opacity {cs.Opacity} z {cs.ZIndex} pos {cs.Position} clip {b.CX0},{b.CY0},{b.CX1},{b.CY1} PL {b.PL.A},{b.PL.D},{b.PL.E},{b.PL.F} rendered {b.Rendered}");
            if (b.Unit is SC s)
            {
                Console.WriteLine($"[dumpsel]   unit real {s.Real} start {s.Start} count {s.Count} fold {s.FoldAlpha}");
                for (int i = s.Start; i < s.Start + Math.Min(s.Count, 12) && i < _cur.Count; i++)
                {
                    ref var it = ref _cur.Items[i];
                    Console.WriteLine($"[dumpsel]   #{i} k{(int)it.Kind} f{(int)it.Flags} R {it.RX},{it.RY} {it.RW}x{it.RH} a{it.Alpha} col {it.C0:x8} K {it.K0},{it.K1},{it.K2},{it.K3} M {it.M00},{it.M11},{it.MTx},{it.MTy}");
                }
            }
            else
                Console.WriteLine($"[dumpsel]   unit {b.Unit?.GetType().Name ?? "none"}");
        }
    }

    // ── [perf-dom] compositor-only opacity changes ─────────────────────────────────────────────────────────────────
    private static readonly List<LayoutBox> _opacityPatches = new();

    /// <summary>[perf-dom] Box <paramref name="box"/>'s opacity changes from <paramref name="oldStyle"/> to <paramref name="newStyle"/> and
    /// nothing else about it: when it is a composited layer in the current list (opacity &lt; 1 before and after, not folded
    /// into a single primitive) the next frame copies the list and sets the layer's composite alpha — what Chrome's
    /// compositor does for opacity animations (no repaint of the layer or its parents). False: the caller repaints.</summary>
    internal static bool PatchOpacity(LayoutBox box, ComputedStyle oldStyle, ComputedStyle newStyle)
    {
        bool staysTranslucent = oldStyle.Opacity > 0 && oldStyle.Opacity < 1 && newStyle.Opacity < 1;
        if (DebugFullRepaint || DomGpu.Exact || !staysTranslucent)
            return false;

        if (box.Unit is not SC { Real: true } cache || cache.CacheGen != _frame || cache.Start + cache.Count > _cur.Count)
            return false;

        if (box.PaintDirty || box.StructureDirty)
            return false;

        // An empty layer draws nothing either way.
        if (cache.FoldAlpha == -2 && cache.Count == 0)
            return true;

        // Opacity was folded directly into a single primitive.
        if (cache.FoldAlpha >= 0 && cache.Count == 1)
        {
            _opacityPatches.Add(box);
            return true;
        }

        if (cache.Count < 2)
            return false;

        ref var beginItem = ref _cur.Items[cache.Start];
        int endIndex = cache.Start + cache.Count - 1;
        bool hasMatchingLayer = beginItem.Kind == DomGpu.KLayerBegin
            && cache.Start + (int)beginItem.Extra == endIndex
            && _cur.Items[endIndex].Alpha > 0;
        if (!hasMatchingLayer)
            return false;

        _opacityPatches.Add(box);
        return true;
    }

    /// <summary>The current list patched in place: only the patched layers' composite alpha changes (a new list version
    /// whose changed span is those instances; every unit keeps its range and stays valid).</summary>
    private static bool PatchBuild()
    {
        long startTime = Prof.T();
        foreach (var box in _opacityPatches)
        {
            bool validCache = box.Unit is SC { Real: true } cache
                && cache.CacheGen == _frame
                && cache.Start + cache.Count <= _cur.Count;
            bool isFoldedSingle = validCache && ((SC)box.Unit!).FoldAlpha >= 0 && ((SC)box.Unit!).Count == 1;
            bool isLayerPair = validCache
                && ((SC)box.Unit!).Count >= 2
                && _cur.Items[((SC)box.Unit!).Start].Kind == DomGpu.KLayerBegin
                && ((SC)box.Unit!).Start + (int)_cur.Items[((SC)box.Unit!).Start].Extra == ((SC)box.Unit!).Start + ((SC)box.Unit!).Count - 1;

            if (!validCache || (!isFoldedSingle && !isLayerPair))
            {
                foreach (var patchedBox in _opacityPatches)
                    Invalidate(patchedBox);
                _opacityPatches.Clear();
                return false;
            }
        }

        // Record damage first (old rects in this version's layer nesting), then mutate in place.
        foreach (var box in _opacityPatches)
        {
            var cache = (SC)box.Unit!;
            Damage.Add(_cur, cache.Start + cache.Count - 1);
        }

        int baseVersion = _cur.Version;
        _cur.NewVersionInPlace();
        foreach (var box in _opacityPatches)
        {
            var cache = (SC)box.Unit!;
            int endIndex = cache.Start + cache.Count - 1;
            if (cache.FoldAlpha >= 0 && cache.Count == 1)
                _cur.Items[endIndex].Alpha = cache.FoldAlpha * box.Style.Opacity;   // PaintLayer's folded primitive
            else
                _cur.Items[endIndex].Alpha = box.Style.Opacity * box.PAlpha;        // PaintLayer's composite alpha
            _cur.Repatched(endIndex);
        }

        // New rects match the old ones (same quad / layer rect, or empty at alpha 0): already damaged above.
        _opacityPatches.Clear();
        Damage.OnPatchedInPlace(baseVersion, _cur.Version);
        Prof.Count("paint.opacityPatches");
        Prof.Add("paint.build", startTime);
        return true;
    }

    /// <summary>Do two styles of a box put it in different places of the paint order?</summary>
    internal static bool StructureDiffers(ComputedStyle a, ComputedStyle b) =>
        a.Position != b.Position || a.ZIndex != b.ZIndex || a.Display != b.Display || (a.Opacity < 1) != (b.Opacity < 1)
        || a.HasTransform != b.HasTransform || (a.Filter.Length > 0) != (b.Filter.Length > 0) || a.Isolation != b.Isolation
        || (a.ClipPath != null) != (b.ClipPath != null) || a.MixBlendMode != b.MixBlendMode || a.HasMask != b.HasMask
        || (a.BackdropFilter.Length > 0) != (b.BackdropFilter.Length > 0);

    // ── entry points ─────────────────────────────────────────────────────────────

    public static void Render(Document doc)
    {
        var sw = Stopwatch.StartNew();
        Prof.FrameStart();
        LayoutEngine.Flush(doc);
        double flushMs = sw.Elapsed.TotalMilliseconds;
        TextureCache.Collect();
        GpuCanvasContext.Collect();   // [dom-gpu] GPU canvases dropped without Dispose
        DomGpu.Lbl("dom: paint (uploads, mips)");
        BuildFrame(doc, flushed: true);
        long gt = Prof.T();
        DomGpu.Submit(_cur, (int)_fbW, (int)_fbH);
        Prof.Add("paint.gpuSubmit", gt);
        Prof.Count("paint.instances", DomGpu.Instances);
        DOM.Input.Publish();
        DOM.lastPaintMs = sw.Elapsed.TotalMilliseconds - flushMs;
        Prof.FrameEnd(sw.Elapsed.TotalMilliseconds, DOM.Frame);
    }

    /// <summary>The display list of the current layout (built now when stale) — hit testing reads its records.</summary>
    internal static DisplayList EnsureHitList(Document doc)
    {
        BuildFrame(doc, flushed: false);
        return _cur;
    }

    /// <summary>Bring the display list up to date: re-walk only the paint units whose boxes changed, copy the others from
    /// the previous list. Returns false when nothing changed.</summary>
    private static bool BuildFrame(Document doc, bool flushed)
    {
        if (!flushed)
            LayoutEngine.Flush(doc);
        var root = doc.documentElement?._box;
        _dpr = DOM.DevicePixelRatio;
        _fbW = Gfx.FramebufferWidth > 0 ? Gfx.FramebufferWidth : DOM.ViewportWidth * _dpr;
        _fbH = Gfx.FramebufferHeight > 0 ? Gfx.FramebufferHeight : DOM.ViewportHeight * _dpr;
        if (_fbW != _lastFbW || _fbH != _lastFbH || _dpr != _lastDpr)
        {
            _lastFbW = _fbW;
            _lastFbH = _fbH;
            _lastDpr = _dpr;
            _full = true;
            _dirty = true;
            _fullWhy = "viewport";
        }
        if (GlyphAtlas.Generation != _glyphGen)
        {
            _full = true;
            _dirty = true;
            _fullWhy = "glyph atlas reset";
        }
        if (GradientLut.Generation != _lutGen)
        {
            _full = true;
            _dirty = true;
            _fullWhy = "gradient table reset";
        }
        if (DebugFullRepaint)
        {
            _full = true;
            _dirty = true;
            _fullWhy = "fullpaint";
        }
        CheckLiveContent(doc);
        FilterChain.CheckRefs();   // [dom-filter] a url() now names another element / its filter region changed: repaint
        bool drag = DOM.Input.DragImageElement is { _connected: true } die && die._box is { Rendered: true } && DOM.Input.X >= 0;
        if (_opacityPatches.Count > 0)
        {
            if (_dirty || _full || drag)
            {
                foreach (var pb in _opacityPatches)
                    Invalidate(pb);
                _opacityPatches.Clear();
            }
            else if (root != null && _root?.Box == root && PatchBuild())
                return true;
        }
        if (!_dirty && !_full && !drag)
            return false;
        if (root == null)
        {
            _prev.Clear();
            _cur.Clear();
            _dirty = false;
            return true;
        }

        long pt = Prof.T(), t0b;
        bool retried = false, finished = false;
        int atlasSize = GlyphAtlas.Size, extra = 0;
        string retryWhy = "atlas retry";
        // (a third walk when the glyph atlas grew during the second: it fits now; [scroll] up to two more when a translation
        // node turned out bad while walking or a scrollbar could not be patched in place)
        for (int attempt = 0; attempt < (GlyphAtlas.Size != atlasSize ? 3 : 2) + extra; attempt++)
        {
            _glyphGen = GlyphAtlas.Generation;
            _lutGen = GradientLut.Generation;
            _fullBuild = _full;
            _full = false;
            _dirty = false;
            _prevGen = _frame;
            _frame++;
            (_prev, _cur) = (_cur, _prev);
            _cur.Clear();
            _cur.Incremental = !_fullBuild && attempt == 0;
            _cur.BaseVersion = _prev.Version;
            long t0 = Prof.T();
            _nodeInv = false;
            UpdateNodes();   // [scroll] the scroll / sticky offsets since the last build (what depends on them is invalidated)
            PrepareTree(root, null, _fullBuild);
            // [scroll] nodes created / re-clipped / made bad while preparing: what depends on them is prepared again
            for (int k = 0; k < 4; k++)
            {
                _nodeInv = false;
                DropBadNodes();
                UpdateNodes();
                if (!_nodeInv)
                    break;
                PrepareTree(root, null, false);
            }
            Prof.Add("paint.prepare", t0);
            if (_root == null || _root.Box != root)
                _root = new SC { Box = root, Real = true };
            root.Unit = _root;
            t0 = Prof.T();
            _propagatedBg = null;
            PaintCanvasBackground(doc, root);
            PaintUnit(_root);
            _cur.FlushCopies();
            Prof.Add("paint.walk", t0);
            // HTML5 drag image: the dragged element, translucent, under the pointer (never cached)
            if (drag && DOM.Input.DragImageElement!._box is { } db)
            {
                PaintDragImage(db, DOM.Input.X - DOM.Input.DragImageX, DOM.Input.Y - DOM.Input.DragImageY);
                Invalidate(db);   // its boxes were prepared at the drag position: recompute them next frame
            }
            // a full glyph atlas / gradient table restarted while building: the earlier instances point at stale entries
            if (GlyphAtlas.Generation == _glyphGen && GradientLut.Generation == _lutGen)
            {
                // [scroll] the node table, the copied node instances moved, the scrollbars of composited scrollers
                bool bad = _badOwners.Count > 0;
                finished = !bad && FinishNodes();
                if (!finished && extra < 2)
                {
                    DropBadNodes();
                    extra++;
                    retried = true;
                    retryWhy = bad ? "scroll node bad" : "scrollbar patch";
                    continue;
                }
                retried = attempt > 0;
                break;
            }
            _full = true;
            retried = true;
            retryWhy = "atlas retry";
        }
        if (!finished)
        {
            DropBadNodes();
            FinishNodes();
        }
        if (_dumpSel != null && DOM.Frame == _dumpFrame)
            DumpSel();
        if (DOM.Frame == _dumpTail)
        {
            int cut = Damage.CutOf(_cur, (int)_fbW, (int)_fbH);
            Console.WriteLine($"[dumptail] frame {DOM.Frame} count {_cur.Count} cut {cut}");
            int last = _cur.Count - 2;
            foreach (var n in DOM.document.querySelectorAll("*"))
                if (n is Element e && e._box?.Unit is SC u && u.Real && ReferenceEquals(u.Box, e._box) && u.Start <= last && last < u.Start + u.Count)
                    Console.WriteLine($"[dumptail]   unit <{e.tagName.ToLowerInvariant()} id={e.id} class={e.getAttribute("class")}> start {u.Start} count {u.Count} layerRoot {IsLayerRoot(u.Box)} isolates {IsolatesBlending(u)} blend {u.Box.Style.MixBlendMode} z {u.Box.Style.ZIndex}");
            for (int i = Math.Max(0, _cur.Count - 40); i < _cur.Count; i++)
            {
                ref var it = ref _cur.Items[i];
                Console.WriteLine($"[dumptail]   #{i} k{(int)it.Kind} f{(int)it.Flags} a{it.Alpha:0.###} b{_cur.Bounds[i]} tex {(_cur.Tex[i] is { } t ? TextureCache.StampOf(t).ToString() : "-")} aux {_cur.Aux[i]?.GetType().Name ?? "-"}");
            }
        }
        // [perf-dom] damage: what differs from the list it was built from (DomGpu redraws only that)
        t0b = Prof.T();
        _cur.FinalizeMeta();
        Damage.OnBuilt(_prev, _cur, (int)_fbW, (int)_fbH, full: _fullBuild || retried, fullWhy: retried ? retryWhy : _fullWhy);
        NodeDamage();   // [scroll]
        Prof.Add("paint.damageMeta", t0b);
        Prof.Add("paint.build", pt);
        return true;
    }

    /// <summary>Repaint live content: canvases drawn since their last paint, the caret blink of the focused field.</summary>
    /// <summary>Layer roots painted with their transform-animating state: a change repaints them (the layer switches between
    /// resampled and drawn directly in full and incremental frames alike).</summary>
    private static readonly Dictionary<LayoutBox, bool> _animatedRoots = new();
    private static List<LayoutBox>? _animDead;
    /// <summary>[casino] Boxes whose own paint animates now (<see cref="Css.Animations.Moving"/>), read by ComputeContext into
    /// <see cref="LayoutBox.PAnim"/>; <c>_animOwn</c>: the ones last invalidated as such. A box that starts or stops animating
    /// repaints with its subtree (its instances move between the static-run rasters and direct drawing in full and
    /// incremental frames alike).</summary>
    private static readonly HashSet<LayoutBox> _animNow = new(), _animOwn = new();
    private static readonly List<(Element e, string? pseudo)> _animMoving = new();
    private static readonly List<LayoutBox> _animDrop = new();

    private static void CheckLiveContent(Document doc)
    {
        if (_svgLive.Count > 0)
        {
            _svgLiveScratch.Clear();
            _svgLiveScratch.AddRange(_svgLive);
            _svgLive.Clear();
            foreach (var sb in _svgLiveScratch)
            if (!RefreshSvg(sb))
                Invalidate(sb);
        }
        _animNow.Clear();
        if (Css.Animations.AnyMoving)
        {
            _animMoving.Clear();
            Css.Animations.Moving(_animMoving);
            foreach (var (e, w) in _animMoving)
            {
                var eb = e._box;
                var mb = w == null ? eb : w == "before" ? eb?.BeforeBox : eb?.AfterBox;
                if (mb is { Rendered: true })
                    _animNow.Add(mb);
            }
        }
        if (_animNow.Count > 0 || _animOwn.Count > 0)
        {
            foreach (var mb in _animNow)
            if (_animOwn.Add(mb))
                Invalidate(mb);
            _animDrop.Clear();
            foreach (var ob in _animOwn)
            if (!_animNow.Contains(ob))
                _animDrop.Add(ob);
            foreach (var ob in _animDrop)
            {
                _animOwn.Remove(ob);
                if (ob.Rendered)
                    Invalidate(ob);
            }
        }
        if (_animatedRoots.Count > 0)
        {
            _animDead?.Clear();
            foreach (var (box, was) in _animatedRoots)
            {
                if (!box.Rendered || box.Element is not { _connected: true } el)
                {
                    (_animDead ??= new()).Add(box);
                    continue;
                }
                if ((box.Style.WillChangeTransform || Css.Animations.TransformAnimating(el, DOM.Now)) != was)
                    Invalidate(box);
            }
            if (_animDead != null)
            foreach (var d in _animDead)
                _animatedRoots.Remove(d);
        }
        if (_liveCanvases.Count > 0)
        {
            List<LayoutBox>? dead = null;
            foreach (var (box, (canvas, ver)) in _liveCanvases)
            {
                if (!box.Rendered || box.Element is not { _connected: true })
                {
                    (dead ??= new()).Add(box);
                    continue;
                }
                if (box.Element is HTMLCanvasElement { _surface: { } surface })
                    surface.BeforePaint();   // [dom-gpu] stamps, conversions
                else
                    canvas.DomFrame();   // [perf-canvas] a 2D canvas: GPU raster on / off, recorded GPU draws rendered
                if (canvas.ContentVersion != ver)
                    Invalidate(box);
            }
            if (dead != null)
            foreach (var d in dead)
                _liveCanvases.Remove(d);
        }
        var focus = doc._active;
        var fb = focus is { _connected: true } && (focus is HTMLInputElement { IsTextLike: true } || focus is HTMLTextAreaElement) ? focus._box : null;
        long phase = fb != null ? (long)(DOM.Now / 500) : -1;
        if (!ReferenceEquals(fb, _caretBox) || phase != _caretPhase)
        {
            Invalidate(_caretBox);
            Invalidate(fb);
            _caretBox = fb;
            _caretPhase = phase;
        }
    }

    private static void PaintDragImage(LayoutBox b, float x, float y)
    {
        HitTester.Suspended = true;
        _dragPrep = true;   // [scroll] device-space contexts (the nodes stay as they are)
        PrepareSubtree(b, null, x, y, 0.6f);
        _dragPrep = false;
        var sc = new SC { Box = b, Real = true };
        Collect(b, sc);
        Sort(sc);
        sc.ListsBuilt = true;
        bool saveFull = _fullBuild;
        _fullBuild = true;   // walk everything (the units' caches are positioned for the page, not the drag image)
        PaintContent(sc);
        _fullBuild = saveFull;
        HitTester.Suspended = false;
    }

    // ── pre-pass: layers, clips, opacity, filters (incremental) ──────────────────

    /// <summary>
    /// Recompute the paint context (layer matrix, origin, clips, opacity, colour filter) of the boxes that changed or whose
    /// ancestors' context changed; stamp the boxes to repaint (RepaintStamp) and their ancestors (SubtreeStamp).
    /// Returns whether anything at or below <paramref name="b"/> needs repainting.
    /// </summary>
    private static bool PrepareTree(LayoutBox b, LayoutBox? p, bool recompute, LayoutBox? owner = null)
    {
        bool self = recompute || b.PaintDirty;
        if (!self && !b.SubtreePaintDirty && !b.StructureDirty)
            return false;
        bool laidOut = b.PaintDirty;
        b.PaintDirty = false;
        b.SubtreePaintDirty = false;
        bool structure = b.StructureDirty;
        b.StructureDirty = false;
        bool changed = false;
        if (self)
        {
            changed = ComputeContext(b, p, float.NaN, float.NaN, 1) || _fullBuild;
            if (changed || laidOut)
            {
                b.RepaintStamp = _frame;
                if (owner != null && !MakesSC(b) && !IsPositioned(b))
                    owner.OwnStamp = _frame;   // [scroll] the unit painting it walks
            }
        }
        bool below = false, structBelow = structure;
        bool kidsRecompute = changed || laidOut;
        var kidOwner = p == null || MakesSC(b) || IsPositioned(b) ? b : owner;   // [scroll] the unit root painting b's in-flow content
        foreach (var c in b.Children)
        {
            if (!c.Rendered)
                continue;
            if (PrepareTree(c, b, kidsRecompute, kidOwner))
                below = true;
            if (c.StructStamp == _frame)
                structBelow = true;
        }
        if (b.MarkerBox is { InlineLevel: false } mk && PrepareTree(mk, b, kidsRecompute, kidOwner))
            below = true;   // [dom-layout] outside ::marker
        if (below)
            b.SubtreeStamp = _frame;
        if (structBelow)
            b.StructStamp = _frame;
        return below || b.RepaintStamp == _frame;
    }

    /// <summary>Recompute the context of a whole subtree (the drag image: positioned at an arbitrary origin).</summary>
    private static void PrepareSubtree(LayoutBox b, LayoutBox? p, float rootX, float rootY, float rootAlpha)
    {
        ComputeContext(b, p, rootX, rootY, rootAlpha);
        foreach (var c in b.Children)
        if (c.Rendered)
            PrepareSubtree(c, b, float.NaN, float.NaN, 1);
        if (b.MarkerBox is { InlineLevel: false } mk)
            PrepareSubtree(mk, b, float.NaN, float.NaN, 1);
    }

    private static readonly ConditionalWeakTable<ComputedStyle, float[]> _filterMatrices = new();

    /// <summary>The paint context of <paramref name="b"/> from its parent's; true when it differs from the previous one.</summary>
    private static bool ComputeContext(LayoutBox b, LayoutBox? p, float rootX, float rootY, float rootAlpha)
    {
        var cs = b.Style;
        var oPL = b.PL;
        float oPOx = b.POx, oPOy = b.POy;
        float oC0 = b.CX0, oC1 = b.CY0, oC2 = b.CX1, oC3 = b.CY1, oCR = b.CR;
        float oI0 = b.IX0, oI1 = b.IY0, oI2 = b.IX1, oI3 = b.IY1, oIR = b.IR;
        float oA = b.PAlpha;
        var oF = b.PFilter;
        bool oAn = b.PAnim;
        int oSN = b.SNode, oNid = b.NodeId;   // [scroll]
        b.PAnim = (p?.PAnim ?? false) || _animNow.Count > 0 && _animNow.Contains(b);   // [casino]
        float ox, oy;
        float[]? own = null;
        // (text boxes share their owner's style: the owner's filter already reached them through the parent)
        // ([dom-filter] a list with url() runs whole and in order on the element's layer: its colour functions are not folded)
        if (cs.Filter.Length > 0 && b.Kind is not (BoxKind.Text or BoxKind.Break) && Filters.HasColorFilter(cs.Filter) && !Filters.HasUrl(cs.Filter))
            own = _filterMatrices.GetValue(cs, s => Filters.ColorMatrix(s.Filter));
        if (p == null)
        {
            b.PL = Affine2.Identity;
            ox = float.IsNaN(rootX) ? b.X : rootX;
            oy = float.IsNaN(rootY) ? b.Y : rootY;
            b.CX0 = 0;
            b.CY0 = 0;
            b.CX1 = _fbW;
            b.CY1 = _fbH;
            b.CR = 0;
            b.PAlpha = rootAlpha;   // opacity is applied when its layer is composited
            b.PFilter = own;
            b.SNode = 0;
        }
        else
        {
            float sx = 0, sy = 0;
            // [scroll] the box whose content b is placed in: its parent — or, for an absolutely positioned / fixed box, its
            // containing block. The scroll offsets, scroll nodes and sticky offsets of the boxes between a containing block and
            // its out-of-flow box do not move it (Chrome: a fixed overlay deep in a scrolled page stays put; an absolute box
            // whose containing block is outside a scroller does not scroll with it); its clip is the containing block's.
            var cbox = p;
            float bx = b.X, by = b.Y;
            bool scrolls = true;
            LayoutBox? src = p;   // the clip: the overflow clip of the containing block chain
            if (b.OutOfFlow && b.Kind is not (BoxKind.Text or BoxKind.Break))
            {
                var (cb, isRoot) = LayoutEngine.ContainingBlockOf(b);
                bool onViewport = isRoot && cs.Position == Position.Fixed;
                src = onViewport ? null : cb;
                scrolls = !onViewport;
                if (cb != p)
                {
                    if (!_dragPrep && PlainChain(b, cb))
                    {
                        cbox = cb;
                        (bx, by) = LayoutEngine.OffsetTo(b, cb);
                    }
                    else
                        scrolls = false;   // (a drag image, or a transform / vertical flow root between: placed from the parent)
                }
            }
            int sn = cbox.SNode;   // [scroll] the translation node the context b hangs from is in
            if (scrolls && cbox.IsScroller && cbox.Element != null)
            {
                int pn = ScrollNodeOf(cbox);
                if (pn != 0)
                    sn = pn;   // [scroll] a composited scroller's content: in its node (the scroll is the node's offset)
                else
                {
                    sx = cbox.Element._scrollX;
                    sy = cbox.Element._scrollY;
                }
            }
            // [scroll] a sticky box with its own node: its sticky offset is the node's
            bool stickyNode = !_dragPrep && WantsStickyNode(b, p);
            float stx = stickyNode ? 0 : b.StickyX, sty = stickyNode ? 0 : b.StickyY;
            ox = cbox.POx + bx - sx + stx;
            oy = cbox.POy + by - sy + sty;   // [dom-layout] sticky offset
            b.PL = p.PL;
            if (!_dragPrep)
            {
                // [scroll] the node it owns as a sticky box (its parent: the node it would be in, its clip: the box's)
                if (stickyNode)
                {
                    if (b.NodeId == 0 || !_nodes[b.NodeId].Sticky)
                    {
                        DropNode(b);
                        b.NodeId = NewNode(b, sticky: true);
                    }
                    if (b.NodeId != 0)
                    {
                        _nodes[b.NodeId].Parent = sn;
                        _nodeClipSrc[b.NodeId] = src;
                        sn = b.NodeId;
                    }
                    else
                    {
                        ox += b.StickyX;
                        oy += b.StickyY;
                    }   // (no node id left: painted at its offset)
                }
                else if (b.NodeId != 0 && _nodes[b.NodeId].Sticky)
                    DropNode(b);
            }
            if (sn != 0 && !_dragPrep)
                NodeClip(b, src, sn);
            else
            {
                b.SNode = 0;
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
            b.PAlpha = p.PAlpha;
            b.PFilter = own == null ? p.PFilter : p.PFilter == null ? own : Filters.Mul(p.PFilter, own);
        }
        if (p?.Ortho is { } ortho)
        {
            // [dom-layout] a child of a vertical flow root: its logical coordinates map through the root's quarter turn
            b.PL = b.PL * Affine2.Scaling(_dpr) * Affine2.Translation(p.POx, p.POy) * ortho * Affine2.Scaling(1 / _dpr);
            ox -= p.POx;
            oy -= p.POy;
        }
        if (cs.HasTransform && b.Kind is not (BoxKind.Inline or BoxKind.Text) && Transforms.Matrix(cs, b.W, b.H, out var t))
        {
            b.PL = b.PL * Affine2.Scaling(_dpr) * Affine2.Translation(ox, oy) * t * Affine2.Scaling(1 / _dpr);
            ox = 0;
            oy = 0;
        }
        b.POx = ox;
        b.POy = oy;
        // the overflow clip for the content
        b.IX0 = b.CX0;
        b.IY0 = b.CY0;
        b.IX1 = b.CX1;
        b.IY1 = b.CY1;
        b.IR = b.CR;
        if (b.Kind is not (BoxKind.Inline or BoxKind.Text or BoxKind.Break) && (cs.OverflowX != Overflow.Visible || cs.OverflowY != Overflow.Visible || cs.ContainPaint) && p != null)
        {
            var (x, y, w, h) = Snap(b, b.BorderL, b.BorderT, b.W - b.BorderL - b.BorderR, b.H - b.BorderT - b.BorderB);
            var (x0, y0, x1, y1) = b.PL.MapRect(x, y, w, h);
            if (cs.OverflowX == Overflow.Visible && !cs.ContainPaint)
            {
                x0 = -1e9f;
                x1 = 1e9f;
            }   // ([scroll] contain: paint clips both)
            if (cs.OverflowY == Overflow.Visible && !cs.ContainPaint)
            {
                y0 = -1e9f;
                y1 = 1e9f;
            }
            float ownR = 0;
            if (cs.HasBorderRadius)
            {
                var r = Radii(b, b.W, b.H);
                float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
                // per corner (tl, tr, br, bl): the padding-box radii; one value when they agree (ClipRadii packs the rest)
                ownR = ClipRadii.Pack(MathF.Max(0, r.x0 - b.BorderL * _dpr) * k, MathF.Max(0, r.x1 - b.BorderR * _dpr) * k,
                                      MathF.Max(0, r.x2 - b.BorderR * _dpr) * k, MathF.Max(0, r.x3 - b.BorderL * _dpr) * k);
            }
            // nested clips: the corners of both that still bite (a scroller flush with a rounded screen keeps its corners)
            b.IR = ClipRadii.Meet(b.IX0, b.IY0, b.IX1, b.IY1, b.IR, x0, y0, x1, y1, ownR);
            b.IX0 = MathF.Max(b.IX0, x0);
            b.IY0 = MathF.Max(b.IY0, y0);
            b.IX1 = MathF.Min(b.IX1, x1);
            b.IY1 = MathF.Min(b.IY1, y1);
        }
        // [scroll] the node it owns as a composited scroller (its parent: the node the scroller is in)
        if (!_dragPrep)
        {
            if (WantsScrollNode(b, p))
            {
                if (b.NodeId == 0 || _nodes[b.NodeId].Sticky)
                {
                    DropNode(b);
                    b.NodeId = NewNode(b, sticky: false);
                }
                if (b.NodeId != 0)
                {
                    _nodes[b.NodeId].Parent = b.SNode;
                    _nodeClipSrc[b.NodeId] = b;
                }
            }
            else if (b.NodeId != 0 && !_nodes[b.NodeId].Sticky)
                DropNode(b);
        }
        return oSN != b.SNode || oNid != b.NodeId || !SameMatrix(oPL, b.PL) || oPOx != b.POx || oPOy != b.POy || oC0 != b.CX0 || oC1 != b.CY0 || oC2 != b.CX1 || oC3 != b.CY1 || oCR != b.CR
            || oI0 != b.IX0 || oI1 != b.IY0 || oI2 != b.IX1 || oI3 != b.IY1 || oIR != b.IR || oA != b.PAlpha || !SameFilter(oF, b.PFilter)
            || oAn != b.PAnim;
    }

    /// <summary>[scroll] Can out-of-flow box <paramref name="b"/> be placed straight from its containing block's context: no
    /// vertical flow root on the way (its quarter turn maps what is below it) and no transform between them (none should be: a
    /// transformed box is a containing block).</summary>
    private static bool PlainChain(LayoutBox b, LayoutBox cb)
    {
        if (cb.Ortho != null)
            return false;
        for (var a = b.Parent; a != null && a != cb; a = a.Parent)
            if (a.Ortho != null || a.Style.HasTransform && a.Kind is not (BoxKind.Inline or BoxKind.Text))
                return false;
        return true;
    }

    private static bool SameMatrix(in Affine2 a, in Affine2 b) => a.A == b.A && a.B == b.B && a.C == b.C && a.D == b.D && a.E == b.E && a.F == b.F;
    private static bool SameFilter(float[]? a, float[]? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null)
            return false;
        return a.AsSpan().SequenceEqual(b);
    }

    // ── stacking contexts ────────────────────────────────────────────────────────

    private static bool IsFlexOrGridItem(LayoutBox c) => c.Parent != null && c.Parent.Kind is BoxKind.Flex or BoxKind.Grid && !c.OutOfFlow && !c.InlineLevel;

    private static bool MakesSC(LayoutBox c) => c.Kind is not (BoxKind.Text or BoxKind.Break) && c.Style.StackingContext(IsFlexOrGridItem(c));

    private static bool IsPositioned(LayoutBox c) => c.Kind is not (BoxKind.Text or BoxKind.Break) && c.Style.Position != Position.Static;

    private static SC UnitOf(LayoutBox c, bool real)
    {
        if (c.Unit is SC s && s.Real == real && ReferenceEquals(s.Box, c))
            return s;
        s = new SC { Box = c, Real = real };
        c.Unit = s;
        return s;
    }

    /// <summary>Build a stacking context's z-ordered lists of paint units (its own domain; nested real stacking contexts
    /// keep theirs).</summary>
    private static void Collect(LayoutBox b, SC ctx)
    {
        foreach (var c in b.Children)
        {
            if (!c.Rendered)
                continue;
            if (MakesSC(c))
            {
                var s = UnitOf(c, real: true);
                int z = c.Style.ZIndex ?? 0;
                if (z < 0)
                    (ctx.Neg ??= new()).Add(s);
                else if (z > 0)
                    (ctx.Pos ??= new()).Add(s);
                else
                    (ctx.Zero ??= new()).Add(s);
            }
            else if (IsPositioned(c))
            {
                (ctx.Zero ??= new()).Add(UnitOf(c, real: false));
                Collect(c, ctx);
            }
            else
                Collect(c, ctx);
        }
    }

    private static void RebuildLists(SC s)
    {
        s.Neg?.Clear();
        s.Zero?.Clear();
        s.Pos?.Clear();
        Collect(s.Box, s);
        Sort(s);
        s.ListsBuilt = true;
        Prof.Count("paint.listRebuilds");
    }

    private static void Sort(SC s)
    {
        // stable sorts by z (List.Sort is unstable)
        if (s.Neg is { Count: > 1 })
            s.Neg = s.Neg.Select((x, i) => (x, i)).OrderBy(t => t.x.Box.Style.ZIndex ?? 0).ThenBy(t => t.i).Select(t => t.x).ToList();
        if (s.Pos is { Count: > 1 })
            s.Pos = s.Pos.Select((x, i) => (x, i)).OrderBy(t => t.x.Box.Style.ZIndex ?? 0).ThenBy(t => t.i).Select(t => t.x).ToList();
    }

    private static bool Skip(LayoutBox c) => !c.Rendered || MakesSC(c) || IsPositioned(c);

    private static bool IsAtomic(LayoutBox c) =>
        (c.InlineLevel && c.Kind is not (BoxKind.Inline or BoxKind.Text or BoxKind.Break)) || IsFlexOrGridItem(c) || c.IsFloat   // [dom-layout] floats paint whole, like atomic inlines
        || c.Parent is { Kind: BoxKind.Inline } && !c.OutOfFlow && c.Kind is not (BoxKind.Inline or BoxKind.Text or BoxKind.Break);   // (and blocks inside inline content)

    /// <summary>Paint a unit: copied from the previous list when nothing in it changed, else walked.</summary>
    private static void PaintUnit(SC s)
    {
        var b = s.Box;
        // ([scroll] a positioned box that is not a stacking context holds only its own content: what changed below it in
        // other units does not make it walk — OwnStamp; a stacking context walks to place the units nested in it)
        if (!_fullBuild && s.CacheGen == _prevGen && b.RepaintStamp != _frame && b.StructStamp != _frame
            && (s.Real || _noOwnStamp ? b.SubtreeStamp : b.OwnStamp) != _frame)
        {
            int dst = _cur.Length, hdst = _cur.HitLength;
            _cur.QueueCopy(_prev, s.Start, s.Count, s.HitStart, s.HitCount);
            Rebase(s, dst - s.Start, hdst - s.HitStart);
            Prof.Count("paint.unitsCopied");
            return;
        }
        Prof.Count("paint.unitsWalked");
        long rl = Prof.T();
        if (s.Real && (!s.ListsBuilt || _fullBuild || b.StructStamp == _frame))
            RebuildLists(s);
        Prof.Add("paint.rebuildLists", rl);
        int start = _cur.Length, hstart = _cur.HitLength;
        _unitStack.Push((s, start));
        PaintContent(s);
        _unitStack.Pop();
        s.Start = start;
        s.Count = _cur.Length - start;
        s.HitStart = hstart;
        s.HitCount = _cur.HitLength - hstart;
        s.CacheGen = _frame;
        s.WalkGen = _frame;
    }

    /// <summary>A copied unit (and the units nested in its range) now lives at another offset of the current list.</summary>
    private static void Rebase(SC s, int delta, int hdelta)
    {
        s.Start += delta;
        s.HitStart += hdelta;
        s.CacheGen = _frame;
        s.CopyGen = _frame;
        if (!s.Real)
            return;
        if (s.Neg != null)
        foreach (var n in s.Neg)
            Rebase(n, delta, hdelta);
        if (s.Zero != null)
        foreach (var n in s.Zero)
            Rebase(n, delta, hdelta);
        if (s.Pos != null)
        foreach (var n in s.Pos)
            Rebase(n, delta, hdelta);
    }

    private static readonly Stack<List<LayoutBox>> _outlinePool = new();

    /// <summary>Does the box composite as a group (offscreen layer): opacity, blur / drop-shadow filters, clip-path.</summary>
    private static bool IsLayerRoot(LayoutBox b)
    {
        var cs = b.Style;
        if (b.Kind is BoxKind.Text or BoxKind.Break)
            return false;
        if (cs.Opacity < 1 || cs.ClipPath != null || cs.HasMask)
            return true;
        if (cs.MixBlendMode != "normal" && b.Parent != null)
            return true;   // [blend] composited against its backdrop
        foreach (var f in cs.Filter)
        if (f.Kind is FilterKind.Blur or FilterKind.DropShadow or FilterKind.Url)
            return true;   // ([dom-filter] url())
        return false;
    }

    /// <summary>[blend] A stacking context (not the root) with a blending child: an isolated group, rendered offscreen so the child
    /// blends with the group's content only (CSS: every stacking context is an isolated group; Blink isolates the ones with
    /// non-isolated blending descendants).</summary>
    private static bool IsolatesBlending(SC s)
    {
        if (s.Box.Parent == null)
            return false;
        static bool Any(List<SC>? l)
        {
            if (l != null)
            foreach (var c in l)
            if (c.Real && c.Box.Style.MixBlendMode != "normal")
                return true;
            return false;
        }
        return Any(s.Neg) || Any(s.Zero) || Any(s.Pos);
    }

    private static void PaintContent(SC s)
    {
        if (s.Real && (IsLayerRoot(s.Box) || IsolatesBlending(s)))
        {
            var split = IsolationSplit(s);
            PaintLayer(s, split);
            if (split != null)
                PaintContentCore(s, split, 2);   // [lx-damage] what paints after the last blending child: outside the group
            return;
        }
        PaintContentCore(s);
    }

    /// <summary>A stacking context composited as a group: begin / end commands around its content (the GPU renders it
    /// offscreen, filters it, clips it, applies its opacity). A single primitive with only opacity folds instead.</summary>
    /// <summary>[lx-damage] A stacking context that is a layer only to isolate its blending children (opacity 1, no filter,
    /// clip-path, mask or blend of its own): its group needs to hold only what paints up to its last blending child — the
    /// rest is drawn over the composited group, which is the same (source-over is associative; the group composites with
    /// source-over at full opacity). The unit painted last that blends, or null (keep the whole group).</summary>
    private static SC? IsolationSplit(SC s)
    {
        var b = s.Box;
        if (_noIsoSplit || DomGpu.Exact || IsLayerRoot(b) || b.PAlpha < 1 || b.Style.BackdropFilter.Length > 0)
            return null;
        SC? last = null;
        static void Scan(List<SC>? l, ref SC? last)
        {
            if (l != null)
            foreach (var c in l)
            if (c.Real && c.Box.Style.MixBlendMode != "normal")
                last = c;
        }
        Scan(s.Neg, ref last);
        Scan(s.Zero, ref last);
        Scan(s.Pos, ref last);
        if (last == null)
            return null;
        // nothing after it may read the backdrop (a backdrop-filter reads up to the group)
        bool after = false, reads = false;
        void Check(List<SC>? l)
        {
            if (l == null)
                return;
            foreach (var c in l)
            {
                if (after && ReadsBackdrop(c.Box))
                    reads = true;
                if (ReferenceEquals(c, last))
                    after = true;
            }
        }
        Check(s.Neg);
        if (after && ReadsBackdropInFlow(b))
            reads = true;
        Check(s.Zero);
        Check(s.Pos);
        return reads ? null : last;
    }

    private static bool ReadsBackdrop(LayoutBox b)
    {
        if (b.Style.BackdropFilter.Length > 0)
            return true;
        foreach (var c in b.Children)
        if (c.Kind is not (BoxKind.Text or BoxKind.Break) && ReadsBackdrop(c))
            return true;
        return false;
    }

    private static bool ReadsBackdropInFlow(LayoutBox b)
    {
        foreach (var c in b.Children)
        if (!Skip(c) && c.Kind is not (BoxKind.Text or BoxKind.Break) && ReadsBackdrop(c))
            return true;
        return false;
    }

    /// <summary>[lx-damage] Env BDV_DOM_NOISOSPLIT=1: an isolation group holds all of its stacking context (A/B).</summary>
    private static readonly bool _noIsoSplit = Environment.GetEnvironmentVariable("BDV_DOM_NOISOSPLIT") == "1";

    private static void PaintLayer(SC s, SC? split = null)
    {
        var b = s.Box;
        var cs = b.Style;
        _cur.FlushCopies();
        int begin = _cur.Count;
        ref var bc = ref _cur.Add(null, null);
        bc.Kind = DomGpu.KLayerBegin;
        // [scroll] a layer is device space: a layer of a node box repaints when the node moves; what it holds must be in the
        // node of the outermost layer (EmitNode)
        int saveLayerNode = _layerNode;
        if (_layerNode < 0)
            _layerNode = b.SNode;
        if (b.SNode != 0)
            NodeDependent(b);
        PaintContentCore(s, split, split != null ? 1 : 0);
        _layerNode = saveLayerNode;
        _cur.FlushCopies();
        var (lnx, lny) = NodeOffset(b);
        DeviceClip(b, false, out float lc0, out float lc1, out float lc2, out float lc3, out float lcr);
        int contentEnd = _cur.Count;
        float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
        LayerEffect? fx = null;
        if (Filters.HasUrl(cs.Filter))
        {
            // [dom-filter] SVG filter graph(s) + CSS functions, in order, on the layer; the reference box is the border box
            var (rx, ry, rw, rh) = Snap(b, 0, 0, b.W, b.H);
            var (bx0, by0, bx1, by1) = b.PL.MapRect(rx, ry, rw, rh);
            bx0 += lnx;
            by0 += lny;
            bx1 += lnx;
            by1 += lny;   // [scroll] (device px)
            if (FilterChain.For(b, cs.Filter, bx0, by0, bx1 - bx0, by1 - by0, _dpr * k) is { } chain)
                (fx ??= new()).Chain = chain;
        }
        else
            foreach (var f in cs.Filter)
            {
                if (f.Kind == FilterKind.Blur)
                    (fx ??= new()).Steps.Add((0, 0, f.Amount * _dpr * k, 0, false));
                else if (f.Kind == FilterKind.DropShadow)
                {
                    var sh = f.Shadow;
                    (fx ??= new()).Steps.Add((sh.X * _dpr * k, sh.Y * _dpr * k, sh.Blur * _dpr * k, DomGpu.Pack(Col(sh.Color, cs)), true));   // drop-shadow(): the length IS the standard deviation (unlike box-shadow)
                }
            }
        bool nested = s.Neg is { Count: > 0 } || s.Zero is { Count: > 0 } || s.Pos is { Count: > 0 };
        int blend = b.Parent != null ? BlendModes.Of(cs.MixBlendMode) : 0;   // [blend]
        if (blend != 0)
            (fx ??= new LayerEffect()).Blend = blend;
        s.FoldAlpha = -1;
        if (fx == null && cs.ClipPath == null && !cs.HasMask && cs.BackdropFilter.Length == 0 && !nested && contentEnd - begin - 1 <= 1)
        {
            // nothing overlaps: fold the opacity into the primitive
            s.FoldAlpha = -2;
            if (contentEnd - begin - 1 == 1)
            {
                _cur.Items[begin] = _cur.Items[begin + 1];
                _cur.Tex[begin] = _cur.Tex[begin + 1];
                _cur.Filt[begin] = _cur.Filt[begin + 1];
                _cur.Aux[begin] = _cur.Aux[begin + 1];
                _cur.Anim[begin] = _cur.Anim[begin + 1];
                _cur.Node[begin] = _cur.Node[begin + 1];
                _cur.NFlag[begin] = _cur.NFlag[begin + 1];
                _cur.NInfo[begin] = _cur.NInfo[begin + 1];   // [scroll]
                s.FoldAlpha = _cur.Items[begin].Alpha;
                _cur.Items[begin].Alpha *= cs.Opacity;
                _cur.Tex[begin + 1] = null;
                _cur.Filt[begin + 1] = null;
                _cur.Aux[begin + 1] = null;
                _cur.Count--;
            }
            else
            {
                _cur.Tex[begin] = null;
                _cur.Count--;
            }
            return;
        }
        // a layer whose transform animates (or will-change: transform) is rastered once and resampled by its transform
        // (Chrome's compositor); the GPU decides whether it qualifies (DomGpu.ResampleOk)
        if (!DomGpu.Exact && b.Element is { } le)
        {
            bool animating = (cs.WillChangeTransform || Css.Animations.TransformAnimating(le, DOM.Now)) && blend == 0;   // ([blend] composites through its backdrop)
            _animatedRoots[b] = animating;
            if (animating)
            {
                fx ??= new LayerEffect();
                fx.Resample = true;
                var pl = b.PL;
                fx.Xf = new Affine2(pl.A, pl.B, pl.C, pl.D, pl.E + lnx, pl.F + lny);
            }   // ([scroll] device px)
        }
        // device bounds of the content (+ the filters' reach), within the framebuffer
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for (int i = begin + 1; i < contentEnd; i++)
        {
            ref var it = ref _cur.Items[i];
            if (it.Kind == DomGpu.KLayerBegin)
                continue;
            float pad = it.Kind == DomGpu.KShadow ? it.P0 * 3 + 2 : 2;
            if (it.Kind == DomGpu.KLayerEnd)
                pad = 0;
            float rx0 = it.RX - pad, ry0 = it.RY - pad, rx1 = it.RX + it.RW + pad, ry1 = it.RY + it.RH + pad;
            NowDevice(i, out float mtx, out float mty, out float k0, out float k1, out float k2, out float k3);   // [scroll]
            float ax = it.M00 * rx0 + it.M01 * ry0 + mtx, ay = it.M10 * rx0 + it.M11 * ry0 + mty;
            float bx = it.M00 * rx1 + it.M01 * ry0 + mtx, by = it.M10 * rx1 + it.M11 * ry0 + mty;
            float cx = it.M00 * rx0 + it.M01 * ry1 + mtx, cy = it.M10 * rx0 + it.M11 * ry1 + mty;
            float dx = it.M00 * rx1 + it.M01 * ry1 + mtx, dy = it.M10 * rx1 + it.M11 * ry1 + mty;
            if (it.Kind == DomGpu.KLayerEnd)
            {
                ax = cx = it.RX;
                bx = dx = it.RX + it.RW;
                ay = by = it.RY;
                cy = dy = it.RY + it.RH;
            }
            float ix0 = MathF.Max(MathF.Min(MathF.Min(ax, bx), MathF.Min(cx, dx)), k0), iy0 = MathF.Max(MathF.Min(MathF.Min(ay, by), MathF.Min(cy, dy)), k1);
            float ix1 = MathF.Min(MathF.Max(MathF.Max(ax, bx), MathF.Max(cx, dx)), k2), iy1 = MathF.Min(MathF.Max(MathF.Max(ay, by), MathF.Max(cy, dy)), k3);
            if (ix1 <= ix0 || iy1 <= iy0)
                continue;
            x0 = MathF.Min(x0, ix0);
            y0 = MathF.Min(y0, iy0);
            x1 = MathF.Max(x1, ix1);
            y1 = MathF.Max(y1, iy1);
        }
        if (fx != null)
            foreach (var st in fx.Steps)
            {
                float reach = MathF.Ceiling(st.sigma * 3) + 1;
                x0 = MathF.Min(x0, x0 + st.dx) - reach;
                y0 = MathF.Min(y0, y0 + st.dy) - reach;
                x1 = MathF.Max(x1, x1 + st.dx) + reach;
                y1 = MathF.Max(y1, y1 + st.dy) + reach;
            }
        if (fx?.Chain is { } fch)
        {
            // [dom-filter] the content carried through the stages: a url() stage covers its filter region (a flood fills it
            // whatever the content); an empty element starts from its border box. SourceGraphic's image bounds: what the
            // content paints (no anti-aliasing pad: Skia's edge modes and lighting kernels end there)
            var (sx0, sy0, sx1, sy1) = TightBounds(begin + 1, contentEnd);
            if (!(sx1 > sx0 && sy1 > sy0))
            {
                sx0 = fch.RefX;
                sy0 = fch.RefY;
                sx1 = fch.RefX + fch.RefW;
                sy1 = fch.RefY + fch.RefH;
            }
            // objectBoundingBox units: the element's visual overflow (border box, box shadows, descendants' overflow; not
            // outlines), like Blink's filter reference box
            var (ox0, oy0, ox1, oy1) = TightBounds(begin + 1, contentEnd, outlines: false);
            ox0 = MathF.Min(ox0, fch.RefX);
            oy0 = MathF.Min(oy0, fch.RefY);
            ox1 = MathF.Max(ox1, fch.RefX + fch.RefW);
            oy1 = MathF.Max(oy1, fch.RefY + fch.RefH);
            fch.SetSourceBounds(sx0, sy0, sx1, sy1, ox0, oy0, ox1, oy1);
            if (!(x1 > x0 && y1 > y0))
            {
                x0 = fch.RefX;
                y0 = fch.RefY;
                x1 = fch.RefX + fch.RefW;
                y1 = fch.RefY + fch.RefH;
            }
            (x0, y0, x1, y1) = fch.LayerRect(x0, y0, x1, y1);
        }
        x0 = MathF.Max(MathF.Floor(x0), MathF.Max(0, lc0));
        y0 = MathF.Max(MathF.Floor(y0), MathF.Max(0, lc1));
        x1 = MathF.Min(MathF.Ceiling(x1), MathF.Min(_fbW, lc2));
        y1 = MathF.Min(MathF.Ceiling(y1), MathF.Min(_fbH, lc3));
        bool empty = !(x1 > x0 && y1 > y0);
        if (empty)
        {
            x0 = y0 = 0;
            x1 = y1 = 1;
        }
        if (cs.ClipPath != null && !empty)
        {
            fx ??= new LayerEffect();
            fx.Mask = ClipMask(b, cs.ClipPath, (int)x0 - (int)lnx, (int)y0 - (int)lny, (int)(x1 - x0), (int)(y1 - y0), fx.Mask);   // ([scroll] its origin in the box's space)
            fx.MaskX = x0;
            fx.MaskY = y0;
        }
        if (cs.HasMask && !empty)
        {
            // [mask] mask-image layers as an alpha mask over the same device rect (multiplied with a clip-path mask)
            fx ??= new LayerEffect();
            var mk = MaskLayers(b, (int)x0 - (int)lnx, (int)y0 - (int)lny, (int)(x1 - x0), (int)(y1 - y0), fx.Mask);   // ([scroll])
            fx.Mask = mk;
            fx.MaskX = x0;
            fx.MaskY = y0;
        }
        int end = _cur.Count;
        ref var ec = ref _cur.Add(null, null);
        ec.Kind = DomGpu.KLayerEnd;
        ec.RX = x0;
        ec.RY = y0;
        ec.RW = x1 - x0;
        ec.RH = y1 - y0;
        ec.Alpha = empty ? 0 : cs.Opacity * b.PAlpha;
        ec.K0 = lc0;
        ec.K1 = lc1;
        ec.K2 = lc2;
        ec.K3 = lc3;
        ec.Extra = lcr;   // (packed corner radii, as the instances' clip; [scroll] device px)
        _cur.Aux[end] = fx;
        ref var bc2 = ref _cur.Items[begin];
        bc2.RX = x0;
        bc2.RY = y0;
        bc2.RW = x1 - x0;
        bc2.RH = y1 - y0;
        bc2.Extra = end - begin;
    }

    /// <summary>[scroll] Instance <paramref name="i"/>'s device translation and clip as of this build. A node instance copied from
    /// the previous list still holds the device form of the frame it was painted in (FinishNodes moves it after the walk); a
    /// layer measured during the walk must see it where its node is now — an isolation group in a scrolled page took its
    /// bounds from where the copied instances were before the scroll, and cut off what had scrolled into view (NSD's reading
    /// room: a blank band over the document cards).</summary>
    private static void NowDevice(int i, out float mtx, out float mty, out float k0, out float k1, out float k2, out float k3)
    {
        ref var it = ref _cur.Items[i];
        mtx = it.MTx;
        mty = it.MTy;
        k0 = it.K0;
        k1 = it.K1;
        k2 = it.K2;
        k3 = it.K3;
        int n = _cur.Node[i];
        if (n == 0 || n >= _nodeCount || !_nodes[n].Live || it.Kind is DomGpu.KLayerBegin or DomGpu.KLayerEnd)
            return;
        ref var ni = ref _cur.NInfo[i];
        ref var nd = ref _nodes[n];
        mtx = ni.Tx + nd.OffX;
        mty = ni.Ty + nd.OffY;
        if ((_cur.NFlag[i] & DisplayList.NClipped) != 0)
            nd.Clip(ni.K0, ni.K1, ni.K2, ni.K3, ni.R, out k0, out k1, out k2, out k3, out _);
        else
        {
            k0 = ni.K0 + nd.OffX;
            k1 = ni.K1 + nd.OffY;
            k2 = ni.K2 + nd.OffX;
            k3 = ni.K3 + nd.OffY;
        }
    }

    /// <summary>[dom-filter] Device bounds of the instances begin..end (their rects through their matrices, within their clips;
    /// shadows with their blur reach; nested layers by their rects).</summary>
    private static (float x0, float y0, float x1, float y1) TightBounds(int begin, int end, bool outlines = true)
    {
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for (int i = begin; i < end; i++)
        {
            ref var it = ref _cur.Items[i];
            if (it.Kind == DomGpu.KLayerBegin)
                continue;
            if (!outlines && it.Kind == DomGpu.KBorder && ((int)it.Flags & DomGpu.FOutline) != 0)
                continue;
            float pad = it.Kind == DomGpu.KShadow ? it.P0 * 3 : 0;
            float rx0 = it.RX - pad, ry0 = it.RY - pad, rx1 = it.RX + it.RW + pad, ry1 = it.RY + it.RH + pad;
            float ax, ay, bx, by, cx, cy, dx, dy;
            NowDevice(i, out float mtx, out float mty, out float k0, out float k1, out float k2, out float k3);   // [scroll]
            if (it.Kind == DomGpu.KLayerEnd)
            {
                ax = cx = it.RX;
                bx = dx = it.RX + it.RW;
                ay = by = it.RY;
                cy = dy = it.RY + it.RH;
            }
            else
            {
                ax = it.M00 * rx0 + it.M01 * ry0 + mtx;
                ay = it.M10 * rx0 + it.M11 * ry0 + mty;
                bx = it.M00 * rx1 + it.M01 * ry0 + mtx;
                by = it.M10 * rx1 + it.M11 * ry0 + mty;
                cx = it.M00 * rx0 + it.M01 * ry1 + mtx;
                cy = it.M10 * rx0 + it.M11 * ry1 + mty;
                dx = it.M00 * rx1 + it.M01 * ry1 + mtx;
                dy = it.M10 * rx1 + it.M11 * ry1 + mty;
            }
            float ix0 = MathF.Max(MathF.Min(MathF.Min(ax, bx), MathF.Min(cx, dx)), k0), iy0 = MathF.Max(MathF.Min(MathF.Min(ay, by), MathF.Min(cy, dy)), k1);
            float ix1 = MathF.Min(MathF.Max(MathF.Max(ax, bx), MathF.Max(cx, dx)), k2), iy1 = MathF.Min(MathF.Max(MathF.Max(ay, by), MathF.Max(cy, dy)), k3);
            if (ix1 <= ix0 || iy1 <= iy0 || it.Alpha <= 0 && it.Kind != DomGpu.KLayerEnd)
                continue;
            x0 = MathF.Min(x0, ix0);
            y0 = MathF.Min(y0, iy0);
            x1 = MathF.Max(x1, ix1);
            y1 = MathF.Max(y1, iy1);
        }
        return (x0, y0, x1, y1);
    }

    /// <summary>clip-path as an alpha mask over the layer's device rect (reference box: the border box).</summary>
    private static Canvas2D ClipMask(LayoutBox b, ClipShape shape, int lx, int ly, int lw, int lh, Canvas2D? reuse)
    {
        var c = reuse != null && reuse.Width == lw && reuse.Height == lh ? reuse : new Canvas2D(Math.Max(1, lw), Math.Max(1, lh));
        c.clearRect(0, 0, lw, lh);
        var m = b.PL;
        // local CSS px (border box) → mask px
        c.setTransform(m.A * _dpr, m.B * _dpr, m.C * _dpr, m.D * _dpr, m.A * b.POx * _dpr + m.C * b.POy * _dpr + m.E - lx, m.B * b.POx * _dpr + m.D * b.POy * _dpr + m.F - ly);
        float w = b.W, h = b.H;
        if (shape.Kind == "url")
        {
            // [dom-filter] an SVG <clipPath> over the border box; a reference that names none clips nothing (Chrome)
            FilterChain.TrackSvgRef(b, shape.Url);
            if (!SvgRaster.ClipPathInto(b.Element, shape.Url, c, w, h))
            {
                c.setTransform(1, 0, 0, 1, 0, 0);
                c.fillStyle = "#fff";
                c.fillRect(0, 0, lw, lh);
            }
            return c;
        }
        c.fillStyle = "#fff";
        var path = new CanvasPath();
        switch (shape.Kind)
        {
            case "polygon":
                for (int i = 0; i < shape.Points.Count; i++)
                {
                    var (px, py) = shape.Points[i];
                    double x = px.Resolve(w), y = py.Resolve(h);
                    if (i == 0)
                        path.moveTo(x, y);
                    else
                        path.lineTo(x, y);
                }
                path.closePath();
                break;
            case "inset":
                {
                    float Ins(int k) => shape.Insets.Length == 0 ? 0 : shape.Insets[Math.Min(k, shape.Insets.Length - 1)].Resolve(k % 2 == 0 ? h : w);
                    float t = Ins(0), r = shape.Insets.Length > 1 ? Ins(1) : t, bo = shape.Insets.Length > 2 ? Ins(2) : t, l = shape.Insets.Length > 3 ? Ins(3) : r;
                    path.rect(l, t, Math.Max(0, w - l - r), Math.Max(0, h - t - bo));
                    break;
                }
            case "circle":
            case "ellipse":
                {
                    float cx = shape.Cx.IsAuto ? w / 2 : shape.Cx.Resolve(w), cy = shape.Cy.IsAuto ? h / 2 : shape.Cy.Resolve(h);
                    float rx, ry;
                    if (shape.Kind == "circle")
                    {
                        float cl = MathF.Min(MathF.Min(cx, w - cx), MathF.Min(cy, h - cy)), fa = MathF.Max(MathF.Max(cx, w - cx), MathF.Max(cy, h - cy));
                        rx = ry = shape.Rx.IsAuto || shape.Rx.IsKeyword ? (shape.RadiusKeyword == "farthest-side" ? fa : cl)
                            : shape.Rx.Resolve(MathF.Sqrt(w * w + h * h) / MathF.Sqrt(2));
                    }
                    else
                    {
                        rx = shape.Rx.IsAuto || shape.Rx.IsKeyword ? MathF.Min(cx, w - cx) : shape.Rx.Resolve(w);
                        ry = shape.Ry.IsAuto || shape.Ry.IsKeyword ? MathF.Min(cy, h - cy) : shape.Ry.Resolve(h);
                    }
                    path.ellipse(cx, cy, Math.Max(0, rx), Math.Max(0, ry), 0, 0, Math.PI * 2);
                    break;
                }
            default:
                path.rect(0, 0, w, h);
                break;
        }
        c.fill(path, shape.EvenOdd ? "evenodd" : "nonzero");
        c.setTransform(1, 0, 0, 1, 0, 0);
        return c;
    }

    // ── [mask] mask-image ──────────────────────────────────────────────────────────────────────────

    private sealed class MaskCache
    {
        public Canvas2D? Canvas; public string Key = "";
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LayoutBox, MaskCache> _masks = new();

    /// <summary>The mask-image layers of <paramref name="b"/> rastered as an alpha mask over the layer's device rect
    /// (lx, ly, lw, lh): each layer is positioned, sized and tiled like a background layer (mask-origin / mask-clip default to
    /// the border box), composited with <c>add</c> (source-over); images contribute their alpha (mask-mode match-source),
    /// gradients theirs. A clip-path mask (<paramref name="clip"/>) multiplies in. Cached per box while nothing changed.</summary>
    private static Canvas2D MaskLayers(LayoutBox b, int lx, int ly, int lw, int lh, Canvas2D? clip)
    {
        var cs = b.Style;
        lw = Math.Max(1, lw);
        lh = Math.Max(1, lh);
        var m = b.PL;
        var key = new System.Text.StringBuilder(128);
        key.Append(lx).Append(',').Append(ly).Append(',').Append(lw).Append(',').Append(lh).Append('|').Append(m.ToString()).Append('|')
           .Append(b.POx).Append(',').Append(b.POy).Append(',').Append(b.W).Append(',').Append(b.H).Append('|').Append(_dpr).Append('|')
           .Append(clip?.ContentVersion ?? -1).Append('|').Append(clip?.GetHashCode() ?? 0);
        foreach (var L in cs.Mask)
        {
            key.Append('|').Append(L.Image?.GetHashCode() ?? 0).Append(L.PosX).Append(L.PosY).Append(L.SizeX).Append(L.SizeY).Append(L.SizeKeyword)
               .Append((int)L.RepeatX).Append((int)L.RepeatY).Append((int)L.Clip).Append((int)L.Origin);
            if (L.Image is UrlImage { Url: var su } && su.TrimStart().StartsWith('#'))
            {
                // [dom-filter] an SVG <mask>: its version in the key; changes inside it repaint the box
                FilterChain.TrackSvgRef(b, su.Trim());
                key.Append('#').Append(FilterChain.SvgVersionOf(b.Element, su.Trim()));
            }
            else if (L.Image is UrlImage u0)
            {
                var r0 = u0.Res ??= ImageRegistry.Resolve(u0.Url);
                key.Append(r0.Failed).Append(r0.Width).Append('x').Append(r0.Height).Append(r0.Canvas?.ContentVersion ?? 0);
            }
        }
        var cache = _masks.GetValue(b, _ => new MaskCache());
        string k = key.ToString();
        if (cache.Canvas != null && cache.Key == k && cache.Canvas.Width == lw && cache.Canvas.Height == lh)
            return cache.Canvas;
        var c = cache.Canvas != null && cache.Canvas.Width == lw && cache.Canvas.Height == lh ? cache.Canvas : new Canvas2D(lw, lh);
        c.setTransform(1, 0, 0, 1, 0, 0);
        c.globalCompositeOperation = "source-over";
        c.globalAlpha = 1;
        c.clearRect(0, 0, lw, lh);
        // border / padding / content boxes in layer px (as PaintBox)
        var (x, y, w, h) = Snap(b, 0, 0, b.W, b.H);
        float bt = b.BorderT * _dpr, bb = b.BorderB * _dpr, bl = b.BorderL * _dpr, br = b.BorderR * _dpr;
        float pt = b.PadT * _dpr, pb = b.PadB * _dpr, pl = b.PadL * _dpr, pr = b.PadR * _dpr;
        (float x, float y, float w, float h) Box(BgBox kb) => kb switch
        {
            BgBox.PaddingBox => (x + bl, y + bt, w - bl - br, h - bt - bb),
            BgBox.ContentBox => (x + bl + pl, y + bt + pt, w - bl - br - pl - pr, h - bt - bb - pt - pb),
            _ => (x, y, w, h),
        };
        for (int li = cs.Mask.Length - 1; li >= 0; li--)
        {
            var L = cs.Mask[li];
            if (L.Image == null)
                continue;
            var area = Box(L.Origin);
            var clipBox = Box(L.Clip);
            if (area.w <= 0 || area.h <= 0 || clipBox.w <= 0 || clipBox.h <= 0)
                continue;
            MaskLayer(c, b, cs, L, area, clipBox, lx, ly);
        }
        if (clip != null)
        {
            c.setTransform(1, 0, 0, 1, 0, 0);
            c.globalCompositeOperation = "destination-in";
            c.drawImage(clip, 0, 0);
            c.globalCompositeOperation = "source-over";
        }
        c.setTransform(1, 0, 0, 1, 0, 0);
        cache.Canvas = c;
        cache.Key = k;
        return c;
    }

    /// <summary>One mask layer into <paramref name="c"/> (device px of the layer rect at lx, ly): the tile geometry of
    /// <see cref="PaintBgLayer"/>, images drawn through the box transform, gradients evaluated per pixel.</summary>
    private static void MaskLayer(Canvas2D c, LayoutBox b, ComputedStyle cs, BgLayer L, (float x, float y, float w, float h) area,
                                  (float x, float y, float w, float h) clip, int lx, int ly)
    {
        float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
        if (L.Image is UrlImage { Url: var mu } && mu.TrimStart().StartsWith('#'))
        {
            // [dom-filter] mask-image: url(#id) naming an SVG <mask>: its luminance over the border box (CSS Masking)
            var pm = b.PL;
            c.save();
            c.setTransform(pm.A * _dpr, pm.B * _dpr, pm.C * _dpr, pm.D * _dpr, pm.A * b.POx * _dpr + pm.C * b.POy * _dpr + pm.E - lx, pm.B * b.POx * _dpr + pm.D * b.POy * _dpr + pm.F - ly);
            SvgRaster.MaskInto(b.Element, mu.Trim(), c, b.W, b.H);
            c.restore();
            return;
        }
        ImageResource? res = null;
        float iw = float.NaN, ih = float.NaN;
        if (L.Image is UrlImage u)
        {
            res = u.Res ??= ImageRegistry.Resolve(u.Url);
            if (res.Failed || res.Width <= 0 || res.Height <= 0)
                return;
            iw = res.Width * _dpr;
            ih = res.Height * _dpr;
        }
        else if (L.Image is not Gradient)
            return;
        float tw, th;
        if (L.SizeKeyword is 1 or 2)
        {
            if (float.IsNaN(iw))
            {
                tw = area.w;
                th = area.h;
            }
            else
            {
                float sc = L.SizeKeyword == 1 ? MathF.Max(area.w / iw, area.h / ih) : MathF.Min(area.w / iw, area.h / ih);
                tw = iw * sc;
                th = ih * sc;
            }
        }
        else
        {
            bool ax = L.SizeX.IsAuto, ay = L.SizeY.IsAuto;
            float sx = ax ? float.NaN : L.SizeX.Resolve(area.w / _dpr) * _dpr;
            float sy = ay ? float.NaN : L.SizeY.Resolve(area.h / _dpr) * _dpr;
            if (float.IsNaN(iw))
            {
                tw = ax ? area.w : sx;
                th = ay ? area.h : sy;
            }
            else if (ax && ay)
            {
                tw = iw;
                th = ih;
            }
            else if (ax)
            {
                th = sy;
                tw = ih > 0 ? sy * iw / ih : iw;
            }
            else if (ay)
            {
                tw = sx;
                th = iw > 0 ? sx * ih / iw : ih;
            }
            else
            {
                tw = sx;
                th = sy;
            }
        }
        if (tw <= 0 || th <= 0)
            return;
        if (L.RepeatX == BgRepeat.Round)
        {
            float n = MathF.Max(1, MathF.Round(area.w / tw));
            tw = area.w / n;
        }
        if (L.RepeatY == BgRepeat.Round)
        {
            float n = MathF.Max(1, MathF.Round(area.h / th));
            th = area.h / n;
        }
        float px = area.x + L.PosX.Resolve((area.w - tw) / _dpr) * _dpr;
        float py = area.y + L.PosY.Resolve((area.h - th) / _dpr) * _dpr;
        bool repX = L.RepeatX != BgRepeat.NoRepeat, repY = L.RepeatY != BgRepeat.NoRepeat;
        float fx0 = clip.x, fy0 = clip.y, fx1 = clip.x + clip.w, fy1 = clip.y + clip.h;
        if (!repX)
        {
            fx0 = MathF.Max(fx0, px);
            fx1 = MathF.Min(fx1, px + tw);
        }
        if (!repY)
        {
            fy0 = MathF.Max(fy0, py);
            fy1 = MathF.Min(fy1, py + th);
        }
        if (fx1 <= fx0 || fy1 <= fy0)
            return;
        var m = b.PL;
        if (res != null)
        {
            var img = res.CanvasFor((int)MathF.Ceiling(tw * k), (int)MathF.Ceiling(th * k));
            if (img == null)
                return;
            c.save();
            c.setTransform(m.A, m.B, m.C, m.D, m.E - lx, m.F - ly);   // layer px → mask px
            c.beginPath();
            c.rect(fx0, fy0, fx1 - fx0, fy1 - fy0);
            c.clip();
            c.imageSmoothingEnabled = cs.ImageRendering is not (ImageRendering.Pixelated or ImageRendering.CrispEdges);
            int i0 = repX ? (int)MathF.Floor((fx0 - px) / tw) : 0, i1 = repX ? (int)MathF.Ceiling((fx1 - px) / tw) : 1;
            int j0 = repY ? (int)MathF.Floor((fy0 - py) / th) : 0, j1 = repY ? (int)MathF.Ceiling((fy1 - py) / th) : 1;
            if ((long)(i1 - i0) * (j1 - j0) > 20000)
            {
                c.restore();
                return;
            }
            for (int j = j0; j < j1; j++)
                for (int i = i0; i < i1; i++)
                    c.drawImage(img, px + i * tw, py + j * th, tw, th);
            c.restore();
            return;
        }
        // gradient: alpha per mask pixel (pixel centre → layer px → tile coordinates)
        var g = (Gradient)L.Image!;
        if (!GradientSetup(g, cs, tw, th, out int kind, out var q, out _, out float t0, out float t1))
            return;
        var stops = _stops.ToList();
        var inv = m.Invert();
        var tmp = new Canvas2D(c.Width, c.Height);
        var px8 = tmp.PremultipliedPixels;
        int W = c.Width, H = c.Height;
        for (int yy = 0; yy < H; yy++)
            for (int xx = 0; xx < W; xx++)
            {
                var (ux, uy) = inv.Map(lx + xx + 0.5f, ly + yy + 0.5f);
                if (ux < fx0 || uy < fy0 || ux >= fx1 || uy >= fy1)
                    continue;
                float tx = ux - px, ty = uy - py;
                if (repX)
                    tx -= MathF.Floor(tx / tw) * tw;
                if (repY)
                    ty -= MathF.Floor(ty / th) * th;
                float tt = kind == DomGpu.FLinear ? (tx - q.a) * q.c + (ty - q.b) * q.d
                    : kind == DomGpu.FRadial ? MathF.Sqrt(MathF.Pow((tx - q.a) * q.c, 2) + MathF.Pow((ty - q.b) * q.d, 2))
                    : (MathF.Atan2(tx - q.a, -(ty - q.b)) - q.c) / (2 * MathF.PI);
                if (kind == DomGpu.FConic)
                    tt -= MathF.Floor(tt);
                if (g.Repeating && t1 > t0)
                    tt = t0 + (tt - t0 - MathF.Floor((tt - t0) / (t1 - t0)) * (t1 - t0));
                float a = GradientLut.AlphaAt(stops, tt);
                byte ab = (byte)Math.Clamp(MathF.Round(a * 255), 0, 255);
                int o = (yy * W + xx) * 4;
                px8[o] = px8[o + 1] = px8[o + 2] = px8[o + 3] = ab;
            }
        tmp.Invalidate();
        c.save();
        c.setTransform(1, 0, 0, 1, 0, 0);
        c.drawImage(tmp, 0, 0);
        c.restore();
    }

    /// <summary>Paint a stacking context's content in CSS order. [lx-damage] <paramref name="mode"/> 1: only up to and including
    /// the unit <paramref name="split"/>; 2: only what comes after it (an isolation group split at its last blending child).</summary>
    private static void PaintContentCore(SC s, SC? split = null, int mode = 0)
    {
        var r = s.Box;
        bool on = mode != 2, done = false;
        void Unit(SC u)
        {
            if (done)
                return;
            if (on)
                PaintUnit(u);
            if (mode != 0 && ReferenceEquals(u, split))
            {
                if (mode == 1)
                    done = true;
                else
                    on = true;
            }
        }
        if (on)
            PaintDecorations(r);
        if (s.Neg != null)
        foreach (var n in s.Neg)
            Unit(n);
        if (on && !done)
        {
            var outlines = _outlinePool.Count > 0 ? _outlinePool.Pop() : new List<LayoutBox>();
            outlines.Clear();
            if (r.Kind == BoxKind.Inline)
                Foreground(r, outlines);
            else if (r.Kind == BoxKind.Replaced)
                PaintReplaced(r);
            else
            {
                BlockBackgrounds(r);
                if (r.Kind == BoxKind.Table)
                    TableCollapsedBorders(r);
                Foreground(r, outlines);
            }
            if (HasOutline(r))
                PaintOutline(r);
            foreach (var o in outlines)
                PaintOutline(o);
            outlines.Clear();
            _outlinePool.Push(outlines);
        }
        if (s.Zero != null)
        foreach (var z in s.Zero)
            Unit(z);
        if (s.Pos != null)
        foreach (var p in s.Pos)
            Unit(p);
    }

    private static void BlockBackgrounds(LayoutBox b)
    {
        foreach (var c in b.Children)
        {
            if (Skip(c) || IsAtomic(c))
                continue;
            if (c.Kind is BoxKind.Inline or BoxKind.Text or BoxKind.Break)
                continue;
            PaintDecorations(c);
            if (c.Kind != BoxKind.Replaced)
                BlockBackgrounds(c);
            if (c.Kind == BoxKind.Table)
                TableCollapsedBorders(c);
        }
    }

    private static void Foreground(LayoutBox b, List<LayoutBox> outlines)
    {
        if (b.MarkerBox is { InlineLevel: false } mk && b.Style.Visibility == Visibility.Visible)
            PaintAtomic(mk, outlines);   // [dom-layout] outside ::marker (replaces dom-text's paint-time ListMarker)
        foreach (var c in b.Children)
        {
            if (Skip(c))
                continue;
            if (IsAtomic(c))
            {
                PaintAtomic(c, outlines);
                continue;
            }
            switch (c.Kind)
            {
                case BoxKind.Text:
                    PaintText(c);
                    break;
                case BoxKind.Break:
                    break;
                case BoxKind.Inline:
                    PaintDecorations(c);
                    Foreground(c, outlines);
                    if (HasOutline(c))
                        outlines.Add(c);
                    break;
                case BoxKind.Replaced:
                    PaintReplaced(c);
                    if (HasOutline(c))
                        outlines.Add(c);
                    break;
                default:
                    Foreground(c, outlines);
                    if (HasOutline(c))
                        outlines.Add(c);
                    break;
            }
        }
    }

    // ── [dom-text] list markers (::marker, outside) ─────────────────────────────────

    /// <summary>The outside marker of a list item (Blink's ListMarker): its text in the ::marker style, baseline-aligned with the
    /// item's first line; a symbol (disc / circle / square) starts ascent·⅔ + 8 px before the content edge, a counter ends at it.</summary>
    private static void ListMarker(LayoutBox b)
    {
        var cs = b.Style;
        if (cs.ListStyleType == "none" || b.Element is not { } el || cs.Visibility != Visibility.Visible)
            return;
        if (el.localName == "summary")
            return;   // (Chrome: an inside disclosure triangle — inside markers are layout: not drawn)
        var ms = el._st?.Pseudo is { } ps && ps.TryGetValue("marker", out var m) ? m : cs;
        if (ms.Display == Display.None)
            return;
        if (!FirstBaseline(b, out float baseline))
            return;
        string text = MarkerText(b, cs.ListStyleType, out bool symbol);
        if (text.Length == 0)
            return;
        var font = LayoutEngine.FontFor(ms);
        var st = TextShaper.Shape(text, font, 0, 0, !ms.KerningNone);
        float start = b.BorderL + b.PadL;
        float x = symbol ? start - MathF.Floor(font.Ascent * 2 / 3) - 8 : start - st.Width;
        var col = Col(ms.Color, ms);
        foreach (var sh in ms.TextShadow)
        {
            var sc = Col(sh.Color, ms);
            _shadowPass = true;
            try
            {
                if (!sc.IsTransparent)
                    Glyphs(b, st, 0, st.Count, font, x + sh.X, baseline + sh.Y, sc, sh.Blur * 0.5f);
            }
            finally { _shadowPass = false; }
        }
        Glyphs(b, st, 0, st.Count, font, x, baseline, col, 0);
    }

    /// <summary>The first line's baseline of a block (its own lines, else its first in-flow child's), in its border-box space.</summary>
    private static bool FirstBaseline(LayoutBox b, out float baseline, int depth = 0)
    {
        baseline = 0;
        if (b.Lines != null)
        foreach (var l in b.Lines)
        if (l.Height > 0 || l.Items.Count > 0)
        {
            baseline = l.Baseline;
            return true;
        }
        if (depth > 8)
            return false;
        foreach (var c in b.Children)
        {
            if (!c.Rendered || c.OutOfFlow || c.Kind is BoxKind.Text or BoxKind.Break or BoxKind.Inline)
                continue;
            if (FirstBaseline(c, out float cb, depth + 1))
            {
                baseline = c.Y + cb;
                return true;
            }
        }
        return false;
    }

    private static string MarkerText(LayoutBox b, string type, out bool symbol)
    {
        symbol = type is "disc" or "circle" or "square" or "disclosure-open" or "disclosure-closed";
        switch (type)
        {
            case "disc":
                return "\u2022 ";
            case "circle":
                return "\u25E6 ";
            case "square":
                return "\u25AA ";
            case "disclosure-open":
                return "\u25BE ";
            case "disclosure-closed":
                return "\u25B8 ";
        }
        if (type.Length >= 2 && type[0] is '"' or '\'')
            return type[1..^1];   // list-style-type: "★ "
        int n = Ordinal(b);
        string num = type switch
        {
            "decimal-leading-zero" => (n is >= 0 and < 10 ? "0" : "") + n.ToString(CultureInfo.InvariantCulture),
            "lower-alpha" or "lower-latin" => Alpha(n, 'a'),
            "upper-alpha" or "upper-latin" => Alpha(n, 'A'),
            "lower-roman" => Roman(n).ToLowerInvariant(),
            "upper-roman" => Roman(n),
            _ => n.ToString(CultureInfo.InvariantCulture),
        };
        return num + ". ";
        static string Alpha(int n, char a)
        {
            if (n <= 0)
                return n.ToString(CultureInfo.InvariantCulture);
            var s = "";
            while (n > 0)
            {
                n--;
                s = (char)(a + n % 26) + s;
                n /= 26;
            }
            return s;
        }
        static string Roman(int n)
        {
            if (n <= 0 || n >= 4000)
                return n.ToString(CultureInfo.InvariantCulture);
            var v = new[] { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
            var r = new[] { "M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I" };
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < v.Length; i++)
            while (n >= v[i])
            {
                sb.Append(r[i]);
                n -= v[i];
            }
            return sb.ToString();
        }
    }

    /// <summary>The list-item counter of an item: its position among its parent's list items (an <c>ol</c>'s <c>start</c> /
    /// <c>reversed</c>, an item's <c>value</c>).</summary>
    private static int Ordinal(LayoutBox b)
    {
        var el = b.Element!;
        var parent = el._parent as Element;
        bool ol = parent is { localName: "ol" }, reversed = ol && parent!.hasAttribute("reversed");
        int count = 0;
        if (reversed)
        for (var c = parent!._first; c != null; c = c._next)
        if (IsItem(c))
            count++;
        int counter = ol && int.TryParse(parent!.getAttribute("start"), out int s0) ? s0 : reversed ? count : 1;
        bool first = true;
        for (Node? c = parent?._first ?? el; c != null; c = c._next)
        {
            if (!IsItem(c))
            {
                if (ReferenceEquals(c, el))
                    break;
                continue;
            }
            if (int.TryParse(((Element)c).getAttribute("value"), out int v))
                counter = v;
            else if (!first)
                counter += reversed ? -1 : 1;
            first = false;
            if (ReferenceEquals(c, el))
                break;
        }
        return counter;
        static bool IsItem(Node n) => n is Element ce && ce._box is { Rendered: true } cb && cb.Style.OriginalDisplay == Display.ListItem;
    }

    private static void PaintAtomic(LayoutBox c, List<LayoutBox> outlines)
    {
        PaintDecorations(c);
        if (c.Kind == BoxKind.Replaced)
            PaintReplaced(c);
        else
        {
            BlockBackgrounds(c);
            if (c.Kind == BoxKind.Table)
                TableCollapsedBorders(c);
            Foreground(c, outlines);
        }
        if (HasOutline(c))
            outlines.Add(c);
    }

    private static bool HasOutline(LayoutBox b) => b.Style.OutlineStyle != BorderStyle.None && b.Style.OutlineWidth > 0 && b.Kind is not (BoxKind.Text or BoxKind.Break);

    // ── helpers ──────────────────────────────────────────────────────────────────

    internal static Element? ElementOf(LayoutBox b)
    {
        for (var x = b; x != null; x = x.Parent)
        {
            if (x.Element != null)
                return x.Element;
            if (x.PseudoOwner != null)
                return x.PseudoOwner;
        }
        return null;
    }

    private static float R(float v) => MathF.Floor(v + 0.5f);

    /// <summary>A rect in the box's border-box coordinates (CSS px) → layer device px, edges snapped like Chrome.</summary>
    private static (float x, float y, float w, float h) Snap(LayoutBox b, float x, float y, float w, float h)
    {
        float x0 = R((b.POx + x) * _dpr), y0 = R((b.POy + y) * _dpr);
        float x1 = R((b.POx + x + w) * _dpr), y1 = R((b.POy + y + h) * _dpr);
        return (x0, y0, x1 - x0, y1 - y0);
    }

    private static (float x, float y, float w, float h) NoSnap(LayoutBox b, float x, float y, float w, float h)
        => ((b.POx + x) * _dpr, (b.POy + y) * _dpr, w * _dpr, h * _dpr);

    internal struct Radii4
    {
        public float x0, x1, x2, x3, y0, y1, y2, y3; public bool Any => x0 > 0 || x1 > 0 || x2 > 0 || x3 > 0;
    }

    /// <summary>Border radii (device px) of the border box w×h (CSS px), scaled down so adjacent radii fit.</summary>
    private static Radii4 Radii(LayoutBox b, float w, float h)
    {
        var cs = b.Style;
        var r = new Radii4();
        if (!cs.HasBorderRadius)
            return r;
        r.x0 = cs.RadiusTLx.Resolve(w);
        r.y0 = cs.RadiusTLy.Resolve(h);
        r.x1 = cs.RadiusTRx.Resolve(w);
        r.y1 = cs.RadiusTRy.Resolve(h);
        r.x2 = cs.RadiusBRx.Resolve(w);
        r.y2 = cs.RadiusBRy.Resolve(h);
        r.x3 = cs.RadiusBLx.Resolve(w);
        r.y3 = cs.RadiusBLy.Resolve(h);
        float f = 1;
        if (r.x0 + r.x1 > w && r.x0 + r.x1 > 0)
            f = MathF.Min(f, w / (r.x0 + r.x1));
        if (r.x3 + r.x2 > w && r.x3 + r.x2 > 0)
            f = MathF.Min(f, w / (r.x3 + r.x2));
        if (r.y0 + r.y3 > h && r.y0 + r.y3 > 0)
            f = MathF.Min(f, h / (r.y0 + r.y3));
        if (r.y1 + r.y2 > h && r.y1 + r.y2 > 0)
            f = MathF.Min(f, h / (r.y1 + r.y2));
        f *= _dpr;
        r.x0 *= f;
        r.x1 *= f;
        r.x2 *= f;
        r.x3 *= f;
        r.y0 *= f;
        r.y1 *= f;
        r.y2 *= f;
        r.y3 *= f;
        // a radius of 0 on either axis is a square corner
        if (r.x0 <= 0 || r.y0 <= 0)
            r.x0 = r.y0 = 0;
        if (r.x1 <= 0 || r.y1 <= 0)
            r.x1 = r.y1 = 0;
        if (r.x2 <= 0 || r.y2 <= 0)
            r.x2 = r.y2 = 0;
        if (r.x3 <= 0 || r.y3 <= 0)
            r.x3 = r.y3 = 0;
        return r;
    }

    /// <summary>Radii shrunk by edge insets (t, r, b, l in device px): inner border / padding / content edges.</summary>
    private static Radii4 Inset(Radii4 r, float t, float rt, float bt, float l)
    {
        var o = new Radii4
        {
            x0 = MathF.Max(0, r.x0 - l),
            y0 = MathF.Max(0, r.y0 - t),
            x1 = MathF.Max(0, r.x1 - rt),
            y1 = MathF.Max(0, r.y1 - t),
            x2 = MathF.Max(0, r.x2 - rt),
            y2 = MathF.Max(0, r.y2 - bt),
            x3 = MathF.Max(0, r.x3 - l),
            y3 = MathF.Max(0, r.y3 - bt),
        };
        if (o.x0 <= 0 || o.y0 <= 0)
            o.x0 = o.y0 = 0;
        if (o.x1 <= 0 || o.y1 <= 0)
            o.x1 = o.y1 = 0;
        if (o.x2 <= 0 || o.y2 <= 0)
            o.x2 = o.y2 = 0;
        if (o.x3 <= 0 || o.y3 <= 0)
            o.x3 = o.y3 = 0;
        return o;
    }

    private static Radii4 Outset(Radii4 r, float s)
    {
        // CSS Backgrounds 3: spread grows radii by s, with the ratio cubic adjustment when r < s
        float Adj(float v) => v <= 0 ? 0 : v >= s ? v + s : v + s * (1 + MathF.Pow(v / s - 1, 3));
        if (s >= 0)
            return new Radii4 { x0 = Adj(r.x0), x1 = Adj(r.x1), x2 = Adj(r.x2), x3 = Adj(r.x3), y0 = Adj(r.y0), y1 = Adj(r.y1), y2 = Adj(r.y2), y3 = Adj(r.y3) };
        return Inset(r, -s, -s, -s, -s);
    }

    /// <summary>A new instance for box <paramref name="b"/> (layer transform, clip, opacity, filter). Everything that may flush
    /// the batch (texture slot, filter table) is resolved BEFORE the instance is appended.</summary>
    private static ref DomGpu.Inst Inst(LayoutBox b, int kind, int flags, float x, float y, float w, float h, bool contentClip = false, Texture? tex = null, bool device = false)
    {
        ref var i = ref _cur.Add(tex, b.PFilter);
        if (b.PAnim)
            _cur.Anim[_cur.Count - 1] = 1;   // [casino]
        var m = device ? Affine2.Identity : b.PL;
        i.M00 = m.A;
        i.M01 = m.C;
        i.MTx = m.E;
        i.Kind = kind;
        i.M10 = m.B;
        i.M11 = m.D;
        i.MTy = m.F;
        i.Flags = flags;
        i.RX = x;
        i.RY = y;
        i.RW = w;
        i.RH = h;
        if (contentClip)
        {
            i.K0 = b.IX0;
            i.K1 = b.IY0;
            i.K2 = b.IX1;
            i.K3 = b.IY1;
            i.Extra = b.IR;
        }
        else
        {
            i.K0 = b.CX0;
            i.K1 = b.CY0;
            i.K2 = b.CX1;
            i.K3 = b.CY1;
            i.Extra = b.CR;
        }
        i.Alpha = b.PAlpha;
        if (b.SNode != 0)
            EmitNode(ref i, b, tex);   // [scroll] painted in a translation node: to device space
        if (TraceSrc != null)
            TraceSrc[_cur.Count - 1] = b;
        return ref i;
    }

    private static void SetRadii(ref DomGpu.Inst i, in Radii4 r)
    {
        i.Rx0 = r.x0;
        i.Rx1 = r.x1;
        i.Rx2 = r.x2;
        i.Rx3 = r.x3;
        i.Ry0 = r.y0;
        i.Ry1 = r.y1;
        i.Ry2 = r.y2;
        i.Ry3 = r.y3;
    }

    private static bool Clipped(LayoutBox b, bool content = false) =>
        content ? b.IX1 <= b.IX0 || b.IY1 <= b.IY0 : b.CX1 <= b.CX0 || b.CY1 <= b.CY0;

    private static CColor Col(CColor c, ComputedStyle cs) => c.Current ? cs.Color : c;

    // ── canvas background (root / body background propagation) ──────────────────

    /// <summary>The last <see cref="PaintCanvasBackground"/> emitted a full-viewport opaque fill (the white canvas, or the
    /// propagated root / body background colour with alpha 1): nothing drawn before the DOM shows through it (the web
    /// host skips its window-copy quad then). Written only by <see cref="PaintCanvasBackground"/>, so it survives
    /// incremental frames that do not rebuild the canvas background.</summary>
    internal static bool CanvasOpaque;

    private static void PaintCanvasBackground(Document doc, LayoutBox root)
    {
        CanvasOpaque = false;
        var html = doc.documentElement;
        var cs = root.Style;
        var src = root;
        bool HasBg(ComputedStyle s) => !s.BackgroundColor.IsTransparent || s.Background.Any(l => l.Image != null);
        if (!HasBg(cs) && doc.body?._box is { Rendered: true } bb && HasBg(bb.Style))
            src = bb;
        if (!HasBg(src.Style))
        {
            // [web] no root / body background: the browser's canvas is white (DOM.whiteCanvas, set by the web host)
            if (DOM.whiteCanvas && DOM.paintCanvasBackground == true)
            {
                ref var w = ref _cur.Add(null, null);
                w.M00 = 1;
                w.M11 = 1;
                w.Kind = DomGpu.KFill;
                w.Flags = DomGpu.FSolid;
                w.RX = 0;
                w.RY = 0;
                w.RW = _fbW;
                w.RH = _fbH;
                w.K0 = 0;
                w.K1 = 0;
                w.K2 = _fbW;
                w.K3 = _fbH;
                w.Alpha = 1;
                w.C0 = DomGpu.Pack(new CColor(255, 255, 255, 1));
                CanvasOpaque = true;
            }
            return;
        }
        _propagatedBg = src.Element;
        bool paint = DOM.paintCanvasBackground ?? (Three.ThreeApp.Instance == null);
        if (!paint)
            return;
        var c = Col(src.Style.BackgroundColor, src.Style);
        if (!c.IsTransparent)
        {
            ref var i = ref _cur.Add(null, null);
            i.M00 = 1;
            i.M11 = 1;
            i.Kind = DomGpu.KFill;
            i.Flags = DomGpu.FSolid;
            i.RX = 0;
            i.RY = 0;
            i.RW = _fbW;
            i.RH = _fbH;
            i.K0 = 0;
            i.K1 = 0;
            i.K2 = _fbW;
            i.K3 = _fbH;
            i.Alpha = 1;
            i.C0 = DomGpu.Pack(c);
            CanvasOpaque = (i.C0 >> 24) == 255;
        }
        // images positioned against the root element's box, painted over the whole canvas
        var layers = src.Style.Background;
        if (layers.Length > 0)
        {
            var (bx, by, bw, bh) = Snap(root, 0, 0, root.W, root.H);
            for (int k = layers.Length - 1; k >= 0; k--)
                if (layers[k].Image != null)
                    PaintBgLayer(root, src.Style, layers[k], (bx, by, bw, bh), (0, 0, _fbW, _fbH), default);
        }
    }

    // ── box decorations ──────────────────────────────────────────────────────────

    private static void PaintDecorations(LayoutBox b)
    {
        long pt = Prof.T();
        try
        {
            PaintDecorationsCore(b);
        }
        finally { Prof.Add("paint.decorations", pt); }
    }

    private static void PaintDecorationsCore(LayoutBox b)
    {
        if (b.Kind is BoxKind.Text or BoxKind.Break)
            return;
        // [dom-layout] tables: the grid rect, part backgrounds behind each cell, collapsed borders (Paint/TablePaint.cs)
        if ((b.Kind is BoxKind.Table or BoxKind.TableSection or BoxKind.TableRow or BoxKind.TableColumn || b.Role == TableRole.Cell) && TableDecorations(b))
            return;
        if (b.MarkerSymbol != 0)
        {
            MarkerSymbol(b);
            return;
        }   // [dom-layout] Paint/TablePaint.cs
        var cs = b.Style;
        var el = ElementOf(b);
        if (b.Kind == BoxKind.Inline)
        {
            if (b.Fragments == null)
                return;
            bool visible = cs.Visibility == Visibility.Visible;
            for (int fi = 0; fi < b.Fragments.Count; fi++)
            {
                var f = b.Fragments[fi];
                if (visible && cs.PointerEvents != PointerEvents.None && el != null)
                    HitTester.Add(b, el, Snap(b, f.X, f.Y, f.W, f.H), default);
                if (!visible || Clipped(b))
                    continue;
                PaintBox(b, f.X, f.Y, f.W, f.H, f.First, f.Last);
            }
            return;
        }
        if (cs.Visibility != Visibility.Visible)
            return;
        var rect = Snap(b, 0, 0, b.W, b.H);
        if (cs.PointerEvents != PointerEvents.None && el != null)
            HitTester.Add(b, el, rect, Radii(b, b.W, b.H));
        if (Clipped(b))
            return;
        if (b.Element != null && ReferenceEquals(b.Element, _propagatedBg))
        {
            PaintBox(b, 0, 0, b.W, b.H, true, true, skipBg: true);
            return;
        }
        PaintBox(b, 0, 0, b.W, b.H, true, true);
    }

    /// <summary>Shadows, background, inset shadows and borders of a border box (or of one fragment of an inline box).</summary>
    private static void PaintBox(LayoutBox b, float lx, float ly, float lw, float lh, bool first, bool last, bool skipBg = false)
    {
        var cs = b.Style;
        var (x, y, w, h) = Snap(b, lx, ly, lw, lh);
        if (w <= 0 && h <= 0)
            return;
        var radii = Radii(b, lw, lh);
        if (!first)
        {
            radii.x0 = radii.y0 = radii.x3 = radii.y3 = 0;
        }
        if (!last)
        {
            radii.x1 = radii.y1 = radii.x2 = radii.y2 = 0;
        }
        // 0. [backdrop] backdrop-filter: the filtered backdrop under everything the box paints
        if (first && !skipBg && cs.BackdropFilter.Length > 0 && w > 0 && h > 0)
            Backdrop(b, cs, x, y, w, h, radii);
        float bt = b.BorderT * _dpr, bb = b.BorderB * _dpr;
        float bl = first ? b.BorderL * _dpr : 0, br = last ? b.BorderR * _dpr : 0;
        // 1. outer box shadows (the first shadow is on top)
        for (int k = cs.BoxShadow.Length - 1; k >= 0; k--)
        {
            var s = cs.BoxShadow[k];
            if (s.Inset)
                continue;
            var c = Col(s.Color, cs);
            if (c.IsTransparent)
                continue;
            float spread = s.Spread * _dpr;
            float sx = x + s.X * _dpr - spread, sy = y + s.Y * _dpr - spread, sw = w + 2 * spread, sh = h + 2 * spread;
            if (sw <= 0 || sh <= 0)
                continue;
            ref var i = ref Inst(b, DomGpu.KShadow, DomGpu.FCutout, sx, sy, sw, sh);
            SetRadii(ref i, Outset(radii, spread));
            i.P0 = s.Blur * 0.5f * _dpr;
            i.P1 = spread;
            i.Q0 = x;
            i.Q1 = y;
            i.Q2 = w;
            i.Q3 = h;
            i.C0 = DomGpu.Pack(c);
        }
        // 2. background colour + image layers
        if (!skipBg)
        {
            var layers = cs.Background;
            var bg = Col(cs.BackgroundColor, cs);
            float pt = b.PadT * _dpr, pb = b.PadB * _dpr, pl = first ? b.PadL * _dpr : 0, pr = last ? b.PadR * _dpr : 0;
            (float, float, float, float) Box(BgBox k) => k switch
            {
                BgBox.PaddingBox => (x + bl, y + bt, w - bl - br, h - bt - bb),
                BgBox.ContentBox => (x + bl + pl, y + bt + pt, w - bl - br - pl - pr, h - bt - bb - pt - pb),
                _ => (x, y, w, h),
            };
            Radii4 BoxRadii(BgBox k) => k switch
            {
                BgBox.PaddingBox => Inset(radii, bt, br, bb, bl),
                BgBox.ContentBox => Inset(radii, bt + pt, br + pr, bb + pb, bl + pl),
                _ => radii,
            };
            bool clipText = layers.Length > 0 && layers[^1].Clip == BgBox.Text;
            if (!bg.IsTransparent && !clipText)
            {
                var clipBox = layers.Length > 0 ? layers[^1].Clip : BgBox.BorderBox;
                var (cx, cy, cw, ch) = Box(clipBox);
                if (cw > 0 && ch > 0)
                {
                    ref var i = ref Inst(b, DomGpu.KFill, DomGpu.FSolid, cx, cy, cw, ch);
                    SetRadii(ref i, BoxRadii(clipBox));
                    i.C0 = DomGpu.Pack(bg);
                }
            }
            for (int k = layers.Length - 1; k >= 0; k--)
            {
                var L = layers[k];
                if (L.Image == null || L.Clip == BgBox.Text)
                    continue;   // background-clip: text → painted with the glyphs
                var clip = Box(L.Clip);
                if (clip.Item3 <= 0 || clip.Item4 <= 0)
                    continue;
                PaintBgLayer(b, cs, L, Box(L.Origin), clip, BoxRadii(L.Clip));
            }
        }
        // 3. inset shadows
        for (int k = cs.BoxShadow.Length - 1; k >= 0; k--)
        {
            var s = cs.BoxShadow[k];
            if (!s.Inset)
                continue;
            var c = Col(s.Color, cs);
            if (c.IsTransparent)
                continue;
            float px = x + bl, py = y + bt, pw = w - bl - br, ph = h - bt - bb;
            if (pw <= 0 || ph <= 0)
                continue;
            float spread = s.Spread * _dpr;
            ref var i = ref Inst(b, DomGpu.KInset, 0, px, py, pw, ph);
            SetRadii(ref i, Inset(radii, bt, br, bb, bl));
            i.P0 = s.Blur * 0.5f * _dpr;
            i.P1 = spread;
            i.Q0 = px + s.X * _dpr + spread;
            i.Q1 = py + s.Y * _dpr + spread;
            i.Q2 = pw - 2 * spread;
            i.Q3 = ph - 2 * spread;
            i.C0 = DomGpu.Pack(c);
        }
        // styled scrollbars sit in their gutter (part of BorderR / BorderB), between the border and the padding box
        bool hasBars = (b.SbW > 0 || b.SbH > 0) && first && last;
        // [underhock] a border-image with "fill" covers the whole box: the bars come after it (Chrome paints them last)
        bool barsLast = hasBars && DOM.newerBrowserRules && cs.BorderImage is { Source: not null };
        if (hasBars)
        {
            if (!barsLast)
                PaintAndRecordScrollbars(b, x, y, w, h);
            br -= b.SbW * _dpr;
            bb -= b.SbH * _dpr;
        }
        // 4. borders (a border-image replaces the border styles)
        bool hasImage = cs.BorderImage is { Source: not null } bimg && first && last && PaintBorderImage(b, cs, bimg, x, y, w, h);
        if (barsLast)
            PaintAndRecordScrollbars(b, x, y, w, h);
        if (hasImage)
            return;
        if (bt > 0 || bb > 0 || bl > 0 || br > 0)
        {
            var ct = BorderColor(cs.BorderTopColor, cs.BorderTopStyle, cs, true);
            var cr = BorderColor(cs.BorderRightColor, cs.BorderRightStyle, cs, false);
            var cb = BorderColor(cs.BorderBottomColor, cs.BorderBottomStyle, cs, false);
            var cl = BorderColor(cs.BorderLeftColor, cs.BorderLeftStyle, cs, true);
            int flags = 0;
            var st = cs.BorderTopStyle;
            if (AllStyle(cs, BorderStyle.Dashed))
                flags |= DomGpu.FDashed;
            else if (AllStyle(cs, BorderStyle.Dotted))
                flags |= DomGpu.FDotted;
            if (TwoStripes(cs, bt, br, bb, bl, out var outer, out var inner))
            {
                // [dom-fixes] double / groove / ridge: two concentric stripes (Blink's DrawDoubleBorder / ridge-groove halves)
                ref var o = ref Inst(b, DomGpu.KBorder, 0, x, y, w, h);
                SetRadii(ref o, radii);
                o.P0 = outer.t;
                o.P1 = outer.r;
                o.P2 = outer.b;
                o.P3 = outer.l;
                o.C0 = DomGpu.Pack(ct);
                o.C1 = DomGpu.Pack(cr);
                o.C2 = DomGpu.Pack(cb);
                o.C3 = DomGpu.Pack(cl);
                var (it, ir, ib, il) = inner.start;
                ref var n = ref Inst(b, DomGpu.KBorder, 0, x + il, y + it, w - il - ir, h - it - ib);
                SetRadii(ref n, Inset(radii, it, ir, ib, il));
                n.P0 = bt - it;
                n.P1 = br - ir;
                n.P2 = bb - ib;
                n.P3 = bl - il;
                n.C0 = DomGpu.Pack(InnerStripeColor(cs.BorderTopColor, cs.BorderTopStyle, cs, true, ct));
                n.C1 = DomGpu.Pack(InnerStripeColor(cs.BorderRightColor, cs.BorderRightStyle, cs, false, cr));
                n.C2 = DomGpu.Pack(InnerStripeColor(cs.BorderBottomColor, cs.BorderBottomStyle, cs, false, cb));
                n.C3 = DomGpu.Pack(InnerStripeColor(cs.BorderLeftColor, cs.BorderLeftStyle, cs, true, cl));
                return;
            }
            ref var i = ref Inst(b, DomGpu.KBorder, flags, x, y, w, h);
            SetRadii(ref i, radii);
            i.P0 = bt;
            i.P1 = br;
            i.P2 = bb;
            i.P3 = bl;
            i.C0 = DomGpu.Pack(ct);
            i.C1 = DomGpu.Pack(cr);
            i.C2 = DomGpu.Pack(cb);
            i.C3 = DomGpu.Pack(cl);
            if (flags != 0 && (radii.x0 > 0 || radii.x1 > 0 || radii.x2 > 0 || radii.x3 > 0))
                RoundedDashes(ref i, cs, radii, w, h, bt, br, bb, bl);
        }
    }

    /// <summary>[dom-fixes] The dash pattern of a dashed / dotted rounded border (Blink's DrawDashedDottedBoxSideFromPath +
    /// StrokeData::SetupPaintDashPathEffect): dashes 3 × the width (2 × from 3 px), gaps 2 × (1 ×), dots = gaps = the width,
    /// the gap stretched / shrunk so a whole number of dashes fills the closed centre-line path (SelectBestDashGap).</summary>
    private static void RoundedDashes(ref DomGpu.Inst i, ComputedStyle cs, Radii4 radii, float w, float h, float bt, float br, float bb, float bl)
    {
        float th = MathF.Max(MathF.Max(bt, bb), MathF.Max(bl, br));
        if (th <= 0)
            return;
        bool dotted = AllStyle(cs, BorderStyle.Dotted);
        float cssW = th / _dpr;
        float dash = dotted ? th : th * (cssW >= 3 ? 2 : 3), gap = dotted ? th : th * (cssW >= 3 ? 1 : 2);
        static float Q(float a, float b) => a <= 0 || b <= 0 ? 0 : MathF.PI / 4 * (3 * (a + b) - MathF.Sqrt((3 * a + b) * (a + 3 * b)));
        float cx0 = MathF.Max(0, radii.x0 - bl / 2), cy0 = MathF.Max(0, radii.y0 - bt / 2), cx1 = MathF.Max(0, radii.x1 - br / 2), cy1 = MathF.Max(0, radii.y1 - bt / 2);
        float cx2 = MathF.Max(0, radii.x2 - br / 2), cy2 = MathF.Max(0, radii.y2 - bb / 2), cx3 = MathF.Max(0, radii.x3 - bl / 2), cy3 = MathF.Max(0, radii.y3 - bb / 2);
        float iw = w - (bl + br) / 2, ih = h - (bt + bb) / 2;
        float len = (iw - cx0 - cx1) + (ih - cy1 - cy2) + (iw - cx2 - cx3) + (ih - cy3 - cy0) + Q(cx0, cy0) + Q(cx1, cy1) + Q(cx2, cy2) + Q(cx3, cy3);
        if (len <= dash * 2)
            return;   // no room for dashes: solid
        // SelectBestDashGap (closed path: as many gaps as dashes)
        float minN = MathF.Floor(len / (dash + gap)), maxN = minN + 1;
        float minGap = minN > 0 ? (len - minN * dash) / minN : float.MaxValue, maxGap = (len - maxN * dash) / maxN;
        float g = maxGap <= 0 || MathF.Abs(minGap - gap) < MathF.Abs(maxGap - gap) ? minGap : maxGap;
        i.S0 = dash;
        i.S1 = dash + g;
        i.S2 = 1;
    }

    /// <summary>[dom-fixes] Sides drawn as two stripes: <c>double</c> (≥ 3 px; Blink's GetDoubleBorderStripeWidths: the outer
    /// stripe (w + 1) / 3, the inner one from (2w + 1) / 3 to the padding edge, a gap between) and <c>groove</c> / <c>ridge</c>
    /// (the outer w / 2 in the inset / outset colours, the inner rest in the opposite ones). Other sides are one full-width
    /// outer stripe. <paramref name="outer"/>: the outer stripe's widths; <paramref name="inner"/>.start: where the inner
    /// stripe begins (device px).</summary>
    private static bool TwoStripes(ComputedStyle cs, float bt, float br, float bb, float bl,
                                   out (float t, float r, float b, float l) outer, out ((float t, float r, float b, float l) start, bool any) inner)
    {
        bool any = false;
        (float o, float s) Side(BorderStyle style, float css, float dev)
        {
            int wpx = (int)MathF.Round(css);
            if (dev <= 0)
                return (0, 0);
            if (style == BorderStyle.Double && wpx >= 3)
            {
                any = true;
                return ((wpx + 1) / 3 * _dpr, (wpx * 2 + 1) / 3 * _dpr);
            }
            if (style is BorderStyle.Groove or BorderStyle.Ridge && wpx >= 2)
            {
                any = true;
                float hlf = wpx / 2 * _dpr;
                return (hlf, hlf);
            }
            return (dev, dev);
        }
        var t = Side(cs.BorderTopStyle, cs.BorderTopWidth, bt);
        var r = Side(cs.BorderRightStyle, cs.BorderRightWidth, br);
        var bo = Side(cs.BorderBottomStyle, cs.BorderBottomWidth, bb);
        var l = Side(cs.BorderLeftStyle, cs.BorderLeftWidth, bl);
        outer = (t.o, r.o, bo.o, l.o);
        inner = ((t.s, r.s, bo.s, l.s), any);
        return any && cs.BorderTopStyle is not (BorderStyle.Dashed or BorderStyle.Dotted);
    }

    /// <summary>[dom-fixes] The inner stripe's colour: a double border's own colour; groove / ridge the opposite shading.</summary>
    private static CColor InnerStripeColor(CColor c, BorderStyle style, ComputedStyle cs, bool topOrLeft, CColor outer) => style switch
    {
        BorderStyle.Groove => BorderColor(c, BorderStyle.Outset, cs, topOrLeft),
        BorderStyle.Ridge => BorderColor(c, BorderStyle.Inset, cs, topOrLeft),
        _ => outer,
    };

    /// <summary>CSS <c>border-image</c> (9-slice): corners scaled into the border widths, edges stretched / repeated /
    /// rounded along the sides, the middle only with <c>fill</c>. Image sources are drawn as textured slices of the
    /// image's raster (SVG rasterised at the scale the slices are shown at); gradient sources are sized to the border image
    /// area and shown through the nine regions unscaled. Returns false when the source can't be drawn (the border styles
    /// paint instead, like the browser for an unloadable image).</summary>
    private static bool PaintBorderImage(LayoutBox b, ComputedStyle cs, BorderImageDef bi, float x, float y, float w, float h)
    {
        float d = _dpr;
        float[] bw = { b.BorderT * d, b.BorderR * d, b.BorderB * d, b.BorderL * d };
        // the border image area: the border box grown by the outsets
        float O(int k) => bi.OutsetIsNumber[k] ? bi.Outset[k].Px * bw[k] : bi.Outset[k].Resolve(0) * d;
        float ax = x - O(3), ay = y - O(0), aw = w + O(1) + O(3), ah = h + O(0) + O(2);
        if (aw <= 0 || ah <= 0)
            return true;
        ImageResource? res = null;
        Gradient? grad = null;
        float iw, ih;   // image size (image px; the area for gradients)
        if (bi.Source is UrlImage u)
        {
            res = u.Res ??= ImageRegistry.Resolve(u.Url);
            if (res.Failed || res.Width <= 0 || res.Height <= 0)
                return false;
            iw = res.Width;
            ih = res.Height;
        }
        else if (bi.Source is Gradient g)
        {
            grad = g;
            iw = aw / d;
            ih = ah / d;
        }
        else
            return false;
        // slices (image px), clamped to the image
        float Sl(int k) => MathF.Min(bi.SlicePct[k] ? bi.Slice[k] / 100f * (k % 2 == 0 ? ih : iw) : bi.Slice[k], k % 2 == 0 ? ih : iw);
        float st = Sl(0), sr = Sl(1), sb = Sl(2), sl = Sl(3);
        // widths (device px): numbers × border width, lengths, auto = the slice size
        float W(int k, float slice) => bi.WidthAuto[k] ? slice * d : bi.WidthIsNumber[k] ? bi.Width[k].Px * bw[k] : bi.Width[k].Resolve((k % 2 == 0 ? ah : aw) / d) * d;
        float wt = W(0, st), wr = W(1, sr), wb = W(2, sb), wl = W(3, sl);
        float f = MathF.Min(wl + wr > 0 ? aw / (wl + wr) : 1, wt + wb > 0 ? ah / (wt + wb) : 1);
        if (f < 1)
        {
            wt *= f;
            wr *= f;
            wb *= f;
            wl *= f;
        }
        if (grad != null)
        {
            if (!GradientSetup(grad, cs, aw, ah, out int kind, out var q, out float row, out float t0, out float t1))
                return true;
            void G(float rx, float ry, float rw, float rh)
            {
                if (rw <= 0 || rh <= 0)
                    return;
                ref var i = ref Inst(b, DomGpu.KFill, kind | (grad.Repeating ? DomGpu.FGradRepeat : 0), rx, ry, rw, rh);
                i.P0 = ax;
                i.P1 = ay;
                i.P2 = aw;
                i.P3 = ah;
                i.Q0 = q.a;
                i.Q1 = q.b;
                i.Q2 = q.c;
                i.Q3 = q.d;
                i.S0 = row;
                i.S1 = t0;
                i.S2 = t1;
            }
            G(ax, ay, wl, wt);
            G(ax + wl, ay, aw - wl - wr, wt);
            G(ax + aw - wr, ay, wr, wt);
            G(ax, ay + wt, wl, ah - wt - wb);
            if (bi.Fill)
                G(ax + wl, ay + wt, aw - wl - wr, ah - wt - wb);
            G(ax + aw - wr, ay + wt, wr, ah - wt - wb);
            G(ax, ay + ah - wb, wl, wb);
            G(ax + wl, ay + ah - wb, aw - wl - wr, wb);
            G(ax + aw - wr, ay + ah - wb, wr, wb);
            return true;
        }
        // raster the source at the scale its slices are shown at (SVG); bitmaps keep their pixels
        float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
        float scale = 1;
        if (res!.IsSvg)
        {
            float sc = 0;
            if (st > 0)
                sc = MathF.Max(sc, wt / st);
            if (sb > 0)
                sc = MathF.Max(sc, wb / sb);
            if (sl > 0)
                sc = MathF.Max(sc, wl / sl);
            if (sr > 0)
                sc = MathF.Max(sc, wr / sr);
            scale = Math.Clamp(sc * k, 0.25f, 8f);
        }
        var canvas = res.CanvasFor((int)MathF.Ceiling(iw * scale), (int)MathF.Ceiling(ih * scale));
        if (canvas == null)
            return false;
        var tex = TextureCache.For(canvas);
        if (tex == null)
            return false;
        int baseFlags = DomGpu.FImage | (cs.ImageRendering is ImageRendering.Pixelated or ImageRendering.CrispEdges ? DomGpu.FNearest : 0);
        // one slice: source rect (image px) into a destination rect, tiled per axis
        void Piece(float sx, float sy, float sw, float sh, float dx, float dy, float dw, float dh, BgRepeat rx, BgRepeat ry, float tileW, float tileH)
        {
            if (sw <= 0 || sh <= 0 || dw <= 0 || dh <= 0)
                return;
            int flags = baseFlags;
            float px = dx, py = dy, pw = dw, ph = dh;
            if (rx != BgRepeat.NoRepeat && tileW > 0)
            {
                if (rx == BgRepeat.Round)
                {
                    float n = MathF.Max(1, MathF.Round(dw / tileW));
                    tileW = dw / n;
                }
                pw = tileW;
                flags |= DomGpu.FRepeatX;
                // repeat: tiles centred on the side; round / space: from the start
                px = rx == BgRepeat.Repeat ? dx + dw / 2 - tileW / 2 - MathF.Ceiling((dw / 2 - tileW / 2) / tileW) * tileW : dx;
            }
            if (ry != BgRepeat.NoRepeat && tileH > 0)
            {
                if (ry == BgRepeat.Round)
                {
                    float n = MathF.Max(1, MathF.Round(dh / tileH));
                    tileH = dh / n;
                }
                ph = tileH;
                flags |= DomGpu.FRepeatY;
                py = ry == BgRepeat.Repeat ? dy + dh / 2 - tileH / 2 - MathF.Ceiling((dh / 2 - tileH / 2) / tileH) * tileH : dy;
            }
            ref var i = ref Inst(b, DomGpu.KFill, flags, dx, dy, dw, dh, tex: tex);
            i.P0 = px;
            i.P1 = py;
            i.P2 = pw;
            i.P3 = ph;
            i.Q0 = sx / iw;
            i.Q1 = sy / ih;
            i.Q2 = (sx + sw) / iw;
            i.Q3 = (sy + sh) / ih;
        }
        float mw = iw - sl - sr, mh = ih - st - sb;          // source middle sizes
        float dmw = aw - wl - wr, dmh = ah - wt - wb;        // destination middle sizes
        // corners
        Piece(0, 0, sl, st, ax, ay, wl, wt, BgRepeat.NoRepeat, BgRepeat.NoRepeat, 0, 0);
        Piece(iw - sr, 0, sr, st, ax + aw - wr, ay, wr, wt, BgRepeat.NoRepeat, BgRepeat.NoRepeat, 0, 0);
        Piece(0, ih - sb, sl, sb, ax, ay + ah - wb, wl, wb, BgRepeat.NoRepeat, BgRepeat.NoRepeat, 0, 0);
        Piece(iw - sr, ih - sb, sr, sb, ax + aw - wr, ay + ah - wb, wr, wb, BgRepeat.NoRepeat, BgRepeat.NoRepeat, 0, 0);
        // edges: the tile keeps the slice's aspect at the border width
        Piece(sl, 0, mw, st, ax + wl, ay, dmw, wt, bi.RepeatX, BgRepeat.NoRepeat, st > 0 ? mw * wt / st : 0, 0);
        Piece(sl, ih - sb, mw, sb, ax + wl, ay + ah - wb, dmw, wb, bi.RepeatX, BgRepeat.NoRepeat, sb > 0 ? mw * wb / sb : 0, 0);
        Piece(0, st, sl, mh, ax, ay + wt, wl, dmh, BgRepeat.NoRepeat, bi.RepeatY, 0, sl > 0 ? mh * wl / sl : 0);
        Piece(iw - sr, st, sr, mh, ax + aw - wr, ay + wt, wr, dmh, BgRepeat.NoRepeat, bi.RepeatY, 0, sr > 0 ? mh * wr / sr : 0);
        if (bi.Fill)
        {
            float hs = st > 0 ? wt / st : sb > 0 ? wb / sb : 1, vs = sl > 0 ? wl / sl : sr > 0 ? wr / sr : 1;
            Piece(sl, st, mw, mh, ax + wl, ay + wt, dmw, dmh, bi.RepeatX, bi.RepeatY, mw * hs, mh * vs);
        }
        return true;
    }

    /// <summary>A part of a scrollbar or a slider, painted like a box with its pseudo-element's style (place in CSS px of the
    /// box it belongs to).</summary>
    internal static void PaintPart(LayoutBox b, ComputedStyle? s, float px, float py, float pw, float ph)
    {
        if (s == null || pw <= 0 || ph <= 0 || s.Display == Display.None)
            return;
        var proxy = new LayoutBox
        {
            Style = s,
            Element = b.Element,
            Kind = BoxKind.Block,
            W = pw,
            H = ph,
            BorderT = s.BorderTopWidth,
            BorderR = s.BorderRightWidth,
            BorderB = s.BorderBottomWidth,
            BorderL = s.BorderLeftWidth,
            PL = b.PL,
            POx = b.POx + px,
            POy = b.POy + py,
            CX0 = b.CX0,
            CY0 = b.CY0,
            CX1 = b.CX1,
            CY1 = b.CY1,
            CR = b.CR,
            IX0 = b.CX0,
            IY0 = b.CY0,
            IX1 = b.CX1,
            IY1 = b.CY1,
            IR = b.CR,
            PAlpha = b.PAlpha,
            PFilter = b.PFilter,
            SNode = b.SNode,
            PAnim = b.PAnim,   // [scroll] (the scroller's own node)
        };
        PaintBox(proxy, 0, 0, pw, ph, true, true);
    }

    private static void PaintAndRecordScrollbars(LayoutBox b, float x, float y, float w, float h)
    {
        int start = _cur.Length;
        PaintScrollbars(b, x, y, w, h);
        RecordScrollbars(b, start, x, y, w, h);   // [scroll] re-emitted in place when only the scroll offset changes
    }

    /// <summary><c>::-webkit-scrollbar</c> / <c>-track</c> / <c>-thumb</c> / <c>-corner</c>: each piece painted like a box
    /// with its pseudo-element style (background colour / gradient, border, radius, box-shadow). The thumb length follows
    /// the visible fraction (at least the bar's thickness), its position the scroll offset. With
    /// <see cref="DOM.newerBrowserRules"/> there is no thumb when nothing can be scrolled, and the bar can be dragged and
    /// clicked (<see cref="ScrollbarPress"/>). (:hover styles of the pieces are not supported.)</summary>
    private static void PaintScrollbars(LayoutBox b, float x, float y, float w, float h)
    {
        var pseudo = b.Element?._st?.Pseudo;
        if (pseudo == null || b.Element == null)
            return;
        pseudo.TryGetValue("-webkit-scrollbar", out var bar);
        pseudo.TryGetValue("-webkit-scrollbar-track", out var track);
        pseudo.TryGetValue("-webkit-scrollbar-thumb", out var thumb);
        pseudo.TryGetValue("-webkit-scrollbar-corner", out var corner);
        var cs = b.Style;
        float d = _dpr;
        float bT = cs.BorderTopWidth, bR = cs.BorderRightWidth, bB = cs.BorderBottomWidth, bL = cs.BorderLeftWidth;
        float ox = x / d - b.POx, oy = y / d - b.POy;     // the box's snapped origin in its own CSS px
        float bw = w / d, bh = h / d;
        var e = b.Element;
        float clientW = b.W - b.BorderL - b.BorderR, clientH = b.H - b.BorderT - b.BorderB;
        void Piece(ComputedStyle? s, float px, float py, float pw, float ph) => PaintPart(b, s, px, py, pw, ph);
        if (b.SbW > 0)
        {
            float tx = ox + bw - bR - b.SbW, ty = oy + bT, tw = b.SbW, th = bh - bT - bB - b.SbH;
            Piece(bar, tx, ty, tw, th);
            Piece(track, tx, ty, tw, th);
            var knob = ScrollThumb.Of(clientH, b.ScrollH, th, tw, e._scrollY);
            if (knob.MaxScroll > 0 || !DOM.newerBrowserRules)
                Piece(thumb, tx, ty + knob.Position, tw, knob.Length);
        }
        if (b.SbH > 0)
        {
            float tx = ox + bL, ty = oy + bh - bB - b.SbH, tw = bw - bL - bR - b.SbW, th = b.SbH;
            Piece(bar, tx, ty, tw, th);
            Piece(track, tx, ty, tw, th);
            var knob = ScrollThumb.Of(clientW, b.ScrollW, tw, th, e._scrollX);
            if (knob.MaxScroll > 0 || !DOM.newerBrowserRules)
                Piece(thumb, tx + knob.Position, ty, knob.Length, th);
        }
        if (b.SbW > 0 && b.SbH > 0)
        {
            float cx = ox + bw - bR - b.SbW, cy = oy + bh - bB - b.SbH;
            if (corner != null)
                Piece(corner, cx, cy, b.SbW, b.SbH);
            else
            {
                var (sx, sy, sw, sh) = Snap(b, cx - ox, cy - oy, b.SbW, b.SbH);
                ref var i = ref Inst(b, DomGpu.KFill, DomGpu.FSolid, sx, sy, sw, sh);
                i.C0 = DomGpu.Pack(CColor.White);
            }   // Chrome's unstyled corner
        }
    }

    /// <summary>[backdrop] A backdrop command: the GPU copies what is drawn behind the border box (within the backdrop root:
    /// the enclosing layer, or the parent target when the box is its own layer root), applies the blur and colour-matrix
    /// functions and draws the result clipped to the border box (largest corner radius).</summary>
    private static void Backdrop(LayoutBox b, ComputedStyle cs, float x, float y, float w, float h, Radii4 radii)
    {
        float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
        var fx = new BackdropEffect { ReadParent = IsLayerRoot(b) };
        var colorOnly = new List<FilterFn>();
        foreach (var f in cs.BackdropFilter)
        {
            if (f.Kind == FilterKind.Blur)
                fx.Sigma = MathF.Sqrt(fx.Sigma * fx.Sigma + MathF.Pow(f.Amount * _dpr * k, 2));
            else if (f.Kind != FilterKind.DropShadow)
                colorOnly.Add(f);
        }
        if (colorOnly.Count > 0)
            fx.Matrix = Filters.ColorMatrix(colorOnly.ToArray());
        if (fx.Sigma < 0.3f && fx.Matrix == null)
            return;
        var (dx0, dy0, dx1, dy1) = b.PL.MapRect(x, y, w, h);
        ref var i = ref Inst(b, DomGpu.KBackdrop, 0, x, y, w, h);
        UnNode(ref i, b, out float bnx, out float bny);   // [scroll] a backdrop reads device pixels: device space, repainted when its node moves
        i.P0 = dx0 + bnx;
        i.P1 = dy0 + bny;
        i.P2 = dx1 - dx0;
        i.P3 = dy1 - dy0;
        i.Q0 = MathF.Max(MathF.Max(radii.x0, radii.x1), MathF.Max(radii.x2, radii.x3)) * k;
        i.Alpha = 1;
        _cur.Aux[_cur.Count - 1] = fx;
    }

    private static bool AllStyle(ComputedStyle cs, BorderStyle s)
        => (cs.BorderTopWidth <= 0 || cs.BorderTopStyle == s) && (cs.BorderRightWidth <= 0 || cs.BorderRightStyle == s)
        && (cs.BorderBottomWidth <= 0 || cs.BorderBottomStyle == s) && (cs.BorderLeftWidth <= 0 || cs.BorderLeftStyle == s);

    /// <summary>Side colour; inset / outset / groove / ridge darken or lighten sides like Blink (Color::Dark / Light). [dom-fixes]
    /// Chrome's current rule (measured): a colour within #202020 of black is too dark to shade — its dark sides use Light(c)
    /// and its light sides Light(Light(c)) (black: #545454 / #a8a8a8); otherwise dark sides use Dark(c) and light sides
    /// Light(c) unless the colour is within #EBEBEB of white.</summary>
    private static CColor BorderColor(CColor c, BorderStyle style, ComputedStyle cs, bool topOrLeft)
    {
        c = Col(c, cs);
        if (style is not (BorderStyle.Inset or BorderStyle.Outset or BorderStyle.Groove or BorderStyle.Ridge))
            return c;
        bool inset = style is BorderStyle.Inset or BorderStyle.Groove;
        bool darken = topOrLeft == inset;
        static int D2(CColor a, int r, int g, int b) => (a.R - r) * (a.R - r) + (a.G - g) * (a.G - g) + (a.B - b) * (a.B - b);
        bool veryDark = D2(c, 0, 0, 0) <= 3 * 0x20 * 0x20;
        if (darken)
            return veryDark ? BlinkLight(c) : BlinkDark(c);
        if (veryDark)
            return BlinkLight(BlinkLight(c));
        return D2(c, 255, 255, 255) >= 3 * 0x14 * 0x14 ? BlinkLight(c) : c;
    }

    private const float ColorScale = 255.99998f;   // nextafterf(256, 0)

    /// <summary>Blink's Color::Dark().</summary>
    private static CColor BlinkDark(CColor c)
    {
        float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f, v = MathF.Max(r, MathF.Max(g, b));
        float m = v == 0 ? 0 : MathF.Max(0, (v - 0.33f) / v);
        return new CColor((byte)(int)(m * r * ColorScale), (byte)(int)(m * g * ColorScale), (byte)(int)(m * b * ColorScale), c.A);
    }

    /// <summary>Blink's Color::Light().</summary>
    private static CColor BlinkLight(CColor c)
    {
        float r = c.R / 255f, g = c.G / 255f, b = c.B / 255f, v = MathF.Max(r, MathF.Max(g, b));
        if (v == 0)
            return new CColor(0x54, 0x54, 0x54, c.A);
        float m = MathF.Min(1, v + 0.33f) / v;
        return new CColor((byte)Math.Min(255, (int)(m * r * ColorScale)), (byte)Math.Min(255, (int)(m * g * ColorScale)), (byte)Math.Min(255, (int)(m * b * ColorScale)), c.A);
    }

    private static void PaintOutline(LayoutBox b)
    {
        if (Clipped(b))
            return;
        var cs = b.Style;
        if (cs.Visibility != Visibility.Visible)
            return;
        float ow = cs.OutlineWidth * _dpr, off = cs.OutlineOffset * _dpr;
        var c = Col(cs.OutlineColor, cs);
        if (cs.OutlineStyle == BorderStyle.Hidden || c.IsTransparent)
            return;
        void One(float lx, float ly, float lw, float lh)
        {
            var (x, y, w, h) = Snap(b, lx, ly, lw, lh);
            var radii = Outset(Radii(b, lw, lh), off + ow);
            float grow = off + ow;
            ref var i = ref Inst(b, DomGpu.KBorder, DomGpu.FOutline | (cs.OutlineStyle == BorderStyle.Dashed ? DomGpu.FDashed : cs.OutlineStyle == BorderStyle.Dotted ? DomGpu.FDotted : 0),
                x - grow, y - grow, w + 2 * grow, h + 2 * grow);
            SetRadii(ref i, radii);
            i.P0 = i.P1 = i.P2 = i.P3 = ow;
            uint pc = DomGpu.Pack(c);
            i.C0 = i.C1 = i.C2 = i.C3 = pc;
        }
        if (b.Kind == BoxKind.Inline)
        {
            if (b.Fragments != null)
            foreach (var f in b.Fragments)
                One(f.X, f.Y, f.W, f.H);
        }
        else
            One(0, 0, b.W, b.H);
    }

    // ── background image layers ──────────────────────────────────────────────────

    /// <summary>[underhock] <c>background-repeat: space</c>: as many whole tiles as fit, the first and the last at the edges and
    /// the rest of the room shared between them; a tile that fits only once stays where <c>background-position</c> puts it.
    /// </summary>
    private static void PaintSpacedTiles(LayoutBox b, ComputedStyle cs, BgLayer layer, (float x, float y, float w, float h) area,
                                         (float x, float y, float w, float h) clip, Radii4 clipRadii, float tileW, float tileH)
    {
        static (int Count, float Step) Spread(BgRepeat repeat, float room, float tile)
        {
            int count = repeat == BgRepeat.Space ? (int)MathF.Floor(room / tile + 0.001f) : 1;
            return count > 1 ? (count, (room - tile) / (count - 1)) : (1, 0);
        }
        var (columns, stepX) = Spread(layer.RepeatX, area.w, tileW);
        var (rows, stepY) = Spread(layer.RepeatY, area.h, tileH);
        var tileLayer = new BgLayer
        {
            Image = layer.Image,
            PosX = layer.PosX,
            PosY = layer.PosY,
            SizeX = Len.Pixels(tileW / _dpr),
            SizeY = Len.Pixels(tileH / _dpr),
            RepeatX = layer.RepeatX == BgRepeat.Space ? BgRepeat.NoRepeat : layer.RepeatX,
            RepeatY = layer.RepeatY == BgRepeat.Space ? BgRepeat.NoRepeat : layer.RepeatY,
            Origin = layer.Origin,
            Clip = layer.Clip,
        };
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                // a tile that is one of several fills its own area, so that the position has no say
                var place = area;
                if (columns > 1)
                    (place.x, place.w) = (area.x + column * stepX, tileW);
                if (rows > 1)
                    (place.y, place.h) = (area.y + row * stepY, tileH);
                PaintBgLayer(b, cs, tileLayer, place, clip, clipRadii);
            }
        }
    }

    private static void PaintBgLayer(LayoutBox b, ComputedStyle cs, BgLayer L, (float x, float y, float w, float h) area,
                                     (float x, float y, float w, float h) clip, Radii4 clipRadii)
    {
        if (area.w <= 0 || area.h <= 0)
            return;
        float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
        ImageResource? res = null;
        float iw = float.NaN, ih = float.NaN;
        if (L.Image is UrlImage u)
        {
            res = u.Res ??= ImageRegistry.Resolve(u.Url);
            if (res.Failed || res.Width <= 0 || res.Height <= 0)
                return;
            iw = res.Width * _dpr;
            ih = res.Height * _dpr;
        }
        else if (L.Image is not Gradient)
            return;
        // tile size
        float tw, th;
        if (L.SizeKeyword is 1 or 2)
        {
            if (float.IsNaN(iw))
            {
                tw = area.w;
                th = area.h;
            }
            else
            {
                float s = L.SizeKeyword == 1 ? MathF.Max(area.w / iw, area.h / ih) : MathF.Min(area.w / iw, area.h / ih);
                tw = iw * s;
                th = ih * s;
            }
        }
        else
        {
            bool ax = L.SizeX.IsAuto, ay = L.SizeY.IsAuto;
            float sx = ax ? float.NaN : L.SizeX.Resolve(area.w / _dpr) * _dpr;
            float sy = ay ? float.NaN : L.SizeY.Resolve(area.h / _dpr) * _dpr;
            if (float.IsNaN(iw))
            {
                tw = ax ? area.w : sx;
                th = ay ? area.h : sy;
            }
            else
            {
                if (ax && ay)
                {
                    tw = iw;
                    th = ih;
                }
                else if (ax)
                {
                    th = sy;
                    tw = ih > 0 ? sy * iw / ih : iw;
                }
                else if (ay)
                {
                    tw = sx;
                    th = iw > 0 ? sx * ih / iw : ih;
                }
                else
                {
                    tw = sx;
                    th = sy;
                }
            }
        }
        if (tw <= 0 || th <= 0)
            return;
        if (DOM.newerBrowserRules && (L.RepeatX == BgRepeat.Space || L.RepeatY == BgRepeat.Space))
        {
            PaintSpacedTiles(b, cs, L, area, clip, clipRadii, tw, th);
            return;
        }
        if (L.RepeatX == BgRepeat.Round)
        {
            float n = MathF.Max(1, MathF.Round(area.w / tw));
            tw = area.w / n;
        }
        if (L.RepeatY == BgRepeat.Round)
        {
            float n = MathF.Max(1, MathF.Round(area.h / th));
            th = area.h / n;
        }
        float px = area.x + L.PosX.Resolve((area.w - tw) / _dpr) * _dpr;
        float py = area.y + L.PosY.Resolve((area.h - th) / _dpr) * _dpr;
        px = R(px);
        py = R(py);
        bool repX = L.RepeatX != BgRepeat.NoRepeat, repY = L.RepeatY != BgRepeat.NoRepeat;
        // painted region: the clip box (no-repeat axes: just the tile)
        float fx0 = clip.x, fy0 = clip.y, fx1 = clip.x + clip.w, fy1 = clip.y + clip.h;
        if (!repX)
        {
            fx0 = MathF.Max(fx0, px);
            fx1 = MathF.Min(fx1, px + tw);
        }
        if (!repY)
        {
            fy0 = MathF.Max(fy0, py);
            fy1 = MathF.Min(fy1, py + th);
        }
        if (fx1 <= fx0 || fy1 <= fy0)
            return;
        bool fullClip = fx0 == clip.x && fy0 == clip.y && fx1 == clip.x + clip.w && fy1 == clip.y + clip.h;
        int flags = (repX ? DomGpu.FRepeatX : 0) | (repY ? DomGpu.FRepeatY : 0);
        if (res != null)
        {
            var canvas = res.CanvasFor((int)MathF.Ceiling(tw * k), (int)MathF.Ceiling(th * k));
            if (canvas == null)
                return;
            bool nearestTile = cs.ImageRendering is ImageRendering.Pixelated or ImageRendering.CrispEdges;
            // [perf-dom] (perf-mem) the mip chain only where the tile is drawn shrunk, as DrawImage
            var tex = TextureCache.For(canvas, mips: !nearestTile && Minified(b.PL, tw, th, canvas.Width, canvas.Height));
            flags |= DomGpu.FImage;
            if (nearestTile)
                flags |= DomGpu.FNearest;
            if (tex == null)
                return;
            ref var i = ref Inst(b, DomGpu.KFill, flags, fx0, fy0, fx1 - fx0, fy1 - fy0, tex: tex);
            if (fullClip)
                SetRadii(ref i, clipRadii);
            i.P0 = px;
            i.P1 = py;
            i.P2 = tw;
            i.P3 = th;
            i.Q0 = 0;
            i.Q1 = 0;
            i.Q2 = 1;
            i.Q3 = 1;
        }
        else
        {
            var g = (Gradient)L.Image!;
            if (!GradientSetup(g, cs, tw, th, out int kind, out var q, out float row, out float t0, out float t1))
                return;
            flags |= kind;
            if (g.Repeating)
                flags |= DomGpu.FGradRepeat;
            ref var i = ref Inst(b, DomGpu.KFill, flags, fx0, fy0, fx1 - fx0, fy1 - fy0);
            if (fullClip)
                SetRadii(ref i, clipRadii);
            i.P0 = px;
            i.P1 = py;
            i.P2 = tw;
            i.P3 = th;
            i.Q0 = q.a;
            i.Q1 = q.b;
            i.Q2 = q.c;
            i.Q3 = q.d;
            i.S0 = row;
            i.S1 = t0;
            i.S2 = t1;
        }
    }

    // ── gradients ──────────────────────────────────────────────────────────────────

    private static readonly List<(CColor c, float pos, bool hint)> _stops = new();
    private static readonly System.Text.StringBuilder _key = new();

    /// <summary>Gradient geometry in tile space (device px): kind flag, q params, LUT row and its t range.</summary>
    private static bool GradientSetup(Gradient g, ComputedStyle cs, float tw, float th, out int kind, out (float a, float b, float c, float d) q,
                                      out float row, out float t0, out float t1)
    {
        q = default;
        row = 0;
        t0 = 0;
        t1 = 1;
        var u = new UnitCtx(cs.FontSize, RootFontSize(), DOM.ViewportWidth, DOM.ViewportHeight);
        float length;   // gradient line / ray length (device px) — stop lengths normalise by it
        switch (g.Kind)
        {
            case GradKind.Linear:
                {
                    kind = DomGpu.FLinear;
                    double a;
                    if (g.SideX != 0 && g.SideY != 0)
                        a = Math.Atan2(g.SideX * th, -g.SideY * tw);   // perpendicular to the other diagonal
                    else
                        a = g.AngleDeg * Math.PI / 180;
                    float dx = (float)Math.Sin(a), dy = (float)-Math.Cos(a);
                    length = MathF.Abs(tw * dx) + MathF.Abs(th * dy);
                    if (length <= 0)
                        return false;
                    float sx = tw / 2 - dx * length / 2, sy = th / 2 - dy * length / 2;
                    q = (sx, sy, dx / length, dy / length);
                    break;
                }
            case GradKind.Radial:
                {
                    kind = DomGpu.FRadial;
                    float cx = g.PosX != null ? Calc.ToLen(g.PosX, u).Resolve(tw / _dpr) * _dpr : tw / 2;
                    float cy = g.PosY != null ? Calc.ToLen(g.PosY, u).Resolve(th / _dpr) * _dpr : th / 2;
                    float rx, ry;
                    if (g.RadiusX != null)
                    {
                        rx = Calc.ToLen(g.RadiusX, u).Resolve(tw / _dpr) * _dpr;
                        ry = g.RadiusY != null ? Calc.ToLen(g.RadiusY, u).Resolve(th / _dpr) * _dpr : rx;
                    }
                    else
                    {
                        float l = cx, r = tw - cx, t = cy, bo = th - cy;
                        float csx = MathF.Min(MathF.Abs(l), MathF.Abs(r)), csy = MathF.Min(MathF.Abs(t), MathF.Abs(bo));
                        float fsx = MathF.Max(MathF.Abs(l), MathF.Abs(r)), fsy = MathF.Max(MathF.Abs(t), MathF.Abs(bo));
                        switch (g.SizeKeyword)
                        {
                            case "closest-side":
                                if (g.Circle)
                                    rx = ry = MathF.Min(csx, csy);
                                else
                                {
                                    rx = csx;
                                    ry = csy;
                                }
                                break;
                            case "farthest-side":
                                if (g.Circle)
                                    rx = ry = MathF.Max(fsx, fsy);
                                else
                                {
                                    rx = fsx;
                                    ry = fsy;
                                }
                                break;
                            case "closest-corner":
                                if (g.Circle)
                                    rx = ry = MathF.Sqrt(csx * csx + csy * csy);
                                else
                                {
                                    rx = csx * MathF.Sqrt(2);
                                    ry = csy * MathF.Sqrt(2);
                                }
                                break;
                            default:
                                if (g.Circle)
                                    rx = ry = MathF.Sqrt(fsx * fsx + fsy * fsy);
                                else
                                {
                                    rx = fsx * MathF.Sqrt(2);
                                    ry = fsy * MathF.Sqrt(2);
                                }
                                break;
                        }
                    }
                    if (rx <= 0 || ry <= 0)
                    {
                        rx = MathF.Max(rx, 1e-3f);
                        ry = MathF.Max(ry, 1e-3f);
                    }
                    length = rx;
                    q = (cx, cy, 1 / rx, 1 / ry);
                    break;
                }
            default:
                {
                    kind = DomGpu.FConic;
                    float cx = g.PosX != null ? Calc.ToLen(g.PosX, u).Resolve(tw / _dpr) * _dpr : tw / 2;
                    float cy = g.PosY != null ? Calc.ToLen(g.PosY, u).Resolve(th / _dpr) * _dpr : th / 2;
                    length = 1;
                    q = (cx, cy, (float)(g.FromDeg * Math.PI / 180), 0);
                    break;
                }
        }
        // resolve stop positions → fractions of the gradient line
        _stops.Clear();
        foreach (var s in g.Stops)
        {
            float p1 = StopPos(s.Pos, g.Kind, length, u), p2 = StopPos(s.Pos2, g.Kind, length, u);
            var c = Col(s.Color, cs);
            if (s.Hint)
            {
                _stops.Add((c, p1, true));
                continue;
            }
            _stops.Add((c, p1, false));
            if (!float.IsNaN(p2))
                _stops.Add((c, p2, false));
        }
        if (_stops.Count == 0)
            return false;
        FixStops(_stops);
        _key.Clear();
        foreach (var (c, p, h) in _stops)
            _key.Append(c.R).Append(',').Append(c.G).Append(',').Append(c.B).Append(',').Append(c.A).Append(h ? '~' : '@').Append(p).Append(';');
        if (_stops.Count(s => !s.hint) == 1)
            _stops.Add((_stops.First(s => !s.hint).c, _stops[^1].pos + 1, false));
        row = GradientLut.RowFor(_key.ToString(), _stops, out t0, out t1);
        if (g.Repeating && t1 - t0 <= 1e-5f)
        {
            // zero-length repeat: Chrome paints the average colour; approximate with the last colour
            t0 = 0;
            t1 = 1e-6f;
        }
        else if (!g.Repeating)
        { /* clamp beyond the end stops */
        }
        return true;
    }

    private static float StopPos(CNode? n, GradKind kind, float length, in UnitCtx u)
    {
        if (n == null)
            return float.NaN;
        var lin = Calc.Eval(n, u);
        if (lin.Bad)
            return float.NaN;
        if (kind == GradKind.Conic)
            return (float)(lin.HasDeg ? lin.Deg / 360 : lin.Pct / 100 + lin.Num / 360);
        return (float)(lin.Pct / 100 + lin.Px * _dpr / length);
    }

    /// <summary>CSS Images 3 colour-stop fix-up: default first / last positions, monotonic positions, even spacing.</summary>
    private static void FixStops(List<(CColor c, float pos, bool hint)> s)
    {
        int firstColor = s.FindIndex(x => !x.hint), lastColor = s.FindLastIndex(x => !x.hint);
        if (firstColor < 0)
            return;
        if (float.IsNaN(s[firstColor].pos))
            s[firstColor] = (s[firstColor].c, 0, false);
        if (float.IsNaN(s[lastColor].pos))
            s[lastColor] = (s[lastColor].c, 1, false);
        float max = float.MinValue;
        for (int i = 0; i < s.Count; i++)
        {
            if (float.IsNaN(s[i].pos))
                continue;
            if (s[i].pos < max)
                s[i] = (s[i].c, max, s[i].hint);
            max = MathF.Max(max, s[i].pos);
        }
        for (int i = 0; i < s.Count; i++)
        {
            if (!float.IsNaN(s[i].pos))
                continue;
            int j = i;
            while (j < s.Count && float.IsNaN(s[j].pos))
                j++;
            float a = s[i - 1].pos, bpos = j < s.Count ? s[j].pos : a;
            int n = j - i + 1;
            for (int k = i; k < j; k++)
                s[k] = (s[k].c, a + (bpos - a) * (k - i + 1) / n, s[k].hint);
            i = j;
        }
        // hints at the edges of their interval collapse to plain positions
        for (int i = s.Count - 1; i >= 0; i--)
            if (s[i].hint && (i == 0 || i == s.Count - 1 || s[i - 1].hint || s[i + 1].hint))
                s.RemoveAt(i);
    }

    private static float RootFontSize() => DOM.document.documentElement?._st?.Style?.FontSize ?? 16;

    // ── text ──────────────────────────────────────────────────────────────────────

    private static void PaintText(LayoutBox t)
    {
        long pt = Prof.T();
        try
        {
            PaintTextCore(t);
        }
        finally { Prof.Add("paint.text", pt); }
    }

    private static void PaintTextCore(LayoutBox t)
    {
        if (t.Fragments == null || t.Fragments.Count == 0)
            return;
        var cs = t.Style;
        var el = ElementOf(t);
        bool visible = cs.Visibility == Visibility.Visible;
        for (int fi = 0; fi < t.Fragments.Count; fi++)
        {
            var f = t.Fragments[fi];
            if (visible && cs.PointerEvents != PointerEvents.None && el != null && f.W > 0)
                HitTester.Add(t, el, Snap(t, f.X, f.Y, f.W, f.H), default);
        }
        if (!visible || Clipped(t))
            return;
        var color = Col(cs.TextFillColor, cs);   // [dom-text] -webkit-text-fill-color (currentcolor = color)
        // decorations propagate from the inline ancestors up to the IFC root
        TextDeco deco = TextDeco.None;
        ComputedStyle? decoStyle = null;
        for (var a = t.Parent; a != null; a = a.Parent)
        {
            if (a.Style.TextDecorationLine != TextDeco.None)
            {
                deco |= a.Style.TextDecorationLine;
                decoStyle ??= a.Style;
            }
            if (a.Kind != BoxKind.Inline)
                break;
        }
        var clipText = ClipTextBackground(t);
        // [dom-text] the document selection: which part of this text is selected, its ::selection highlight
        int selS = 0, selE = 0;
        bool hasSel = t.TextNode != null && SelectionPaint.Of(t.TextNode, out selS, out selE) && TextPositions.Selectable(t);
        var hl = hasSel ? SelectionPaint.StyleOf(t) : default;
        for (int fi = 0; fi < t.Fragments.Count; fi++)
        {
            var f = t.Fragments[fi];
            if (f.Shaped == null || f.Font == null)
                continue;
            int ss = 0, se = 0;
            bool lineBreak = false;
            bool fsel = hasSel && TextPositions.FragmentSelection(t, fi, selS, selE, SelectionPaint.EndNode!, SelectionPaint.EndOffset, out ss, out se, out lineBreak);
            bool split = fsel && se > ss && (hl.color != null || hl.shadow != null);
            if (f.End > f.Start || f.Ellipsis)
            {
                // Blink's highlight painter: the originating text's shadows first, then the selection background, then the text
                // (a ::selection text-shadow is painted with the selected text, above the background)
                var shadows = cs.TextShadow;
                _shadowPass = shadows.Length > 0;
                try
                {
                    for (int k = shadows.Length - 1; k >= 0; k--)
                    {
                        var s = shadows[k];
                        var sc = Col(s.Color, cs);
                        if (sc.IsTransparent)
                            continue;
                        if (split && hl.shadow != null)
                        {
                            Glyphs(t, f.Shaped, f.Start, ss, f.Font, f.X + s.X, f.Baseline + s.Y, sc, s.Blur * 0.5f, x0: f.Shaped.X[f.Start]);
                            Glyphs(t, f.Shaped, se, f.End, f.Font, f.X + s.X, f.Baseline + s.Y, sc, s.Blur * 0.5f, x0: f.Shaped.X[f.Start]);
                        }
                        else
                            Glyphs(t, f.Shaped, f.Start, f.End, f.Font, f.X + s.X, f.Baseline + s.Y, sc, s.Blur * 0.5f);
                        if (f.Ellipsis)
                            Ellipsis(t, f, cs, sc, s.X, s.Y, s.Blur * 0.5f);
                    }
                }
                finally { _shadowPass = false; }
                if (fsel)
                    SelectionBackground(t, f, ss, se, lineBreak, Col(hl.bg, cs));
                if (split && hl.shadow is { } selShadows)
                {
                    for (int k = selShadows.Length - 1; k >= 0; k--)
                    {
                        var s = selShadows[k];
                        var sc = Col(s.Color, cs);
                        if (sc.IsTransparent)
                            continue;
                        _shadowPass = true;
                        try
                        {
                            Glyphs(t, f.Shaped, ss, se, f.Font, f.X + s.X, f.Baseline + s.Y, sc, s.Blur * 0.5f, x0: f.Shaped.X[f.Start]);
                        }
                        finally { _shadowPass = false; }
                    }
                }
                // an ancestor's background-clip: text background, shown through the glyphs (under the text colour)
                if (clipText is { } ct)
                {
                    if (ct.grad == null)
                        Glyphs(t, f.Shaped, f.Start, f.End, f.Font, f.X, f.Baseline, ct.color, 0);
                    else
                    {
                        _glyphGrad = ct;
                        Glyphs(t, f.Shaped, f.Start, f.End, f.Font, f.X, f.Baseline, CColor.White, 0);
                        _glyphGrad = null;
                    }
                }
                // [stroke] -webkit-text-stroke: under the fill with paint-order: stroke, else its centred band over the fill
                var strokeCol = cs.TextStrokeWidth > 0 ? Col(cs.TextStrokeColor, cs) : CColor.Transparent;
                bool strokeFirst = !strokeCol.IsTransparent && cs.Svg.PaintOrder.TrimStart().StartsWith("stroke", StringComparison.Ordinal);
                if (strokeFirst)
                    Glyphs(t, f.Shaped, f.Start, f.End, f.Font, f.X, f.Baseline, strokeCol, 0, cs.TextStrokeWidth, false);
                if (split)
                {
                    // [dom-text] the selected glyphs in the ::selection colour, the rest in the text's
                    float x0s = f.Shaped.X[f.Start];
                    Glyphs(t, f.Shaped, f.Start, ss, f.Font, f.X, f.Baseline, color, 0, x0: x0s);
                    Glyphs(t, f.Shaped, ss, se, f.Font, f.X, f.Baseline, hl.color is { } hc ? Col(hc, cs) : color, 0, x0: x0s);
                    Glyphs(t, f.Shaped, se, f.End, f.Font, f.X, f.Baseline, color, 0, x0: x0s);
                }
                else
                    Glyphs(t, f.Shaped, f.Start, f.End, f.Font, f.X, f.Baseline, color, 0);
                if (!strokeCol.IsTransparent && !strokeFirst)
                    Glyphs(t, f.Shaped, f.Start, f.End, f.Font, f.X, f.Baseline, strokeCol, 0, cs.TextStrokeWidth, true);
                if (f.Ellipsis)
                    Ellipsis(t, f, cs, color, 0, 0, 0);
            }
            else if (fsel)
                SelectionBackground(t, f, ss, se, lineBreak, Col(hl.bg, cs));
            if (deco != TextDeco.None && f.W > 0)
            {
                if (fsel && se > ss)
                {
                    float sx0 = f.X + f.Shaped.X[ss] - f.Shaped.X[f.Start], sx1 = f.X + f.Shaped.X[se] - f.Shaped.X[f.Start];
                    Decorations(t, f, deco, decoStyle ?? cs, cs, sx0, sx1, hl.color is { } dc ? Col(dc, cs) : color);
                }
                else
                    Decorations(t, f, deco, decoStyle ?? cs, cs);
            }
        }
    }

    /// <summary>[dom-text] Paint the selection highlight of fragment <paramref name="f"/> (rendered [s, e), plus a space for a selected
    /// line break): from the selected characters' left to right edge over the whole line box (LayoutNG's
    /// ExpandSelectionRectToLineHeight), edges snapped. Returns whether anything of the fragment is selected.</summary>
    private static bool SelectionBackground(LayoutBox t, in Fragment f, int s, int e, bool lineBreak, CColor bg)
    {
        if (e <= s && !lineBreak)
            return false;
        if (bg.IsTransparent)
            return true;
        var sh = f.Shaped!;
        float x0 = f.X + sh.X[s] - sh.X[f.Start], x1 = f.X + sh.X[e] - sh.X[f.Start];
        x1 = MathF.Min(x1, f.X + MathF.Max(0, f.W));   // a hanging space at a soft wrap is not drawn
        if (x0 > x1)
            x0 = x1;
        if (lineBreak)
            x1 += f.Font!.SpaceAdvance;
        float top = f.Y, h = f.H;
        if (t.IfcRoot?.Lines is { } lines && f.Line < lines.Count)
        {
            top = lines[f.Line].Top;
            h = lines[f.Line].Height;
        }
        if (x1 <= x0 || h <= 0)
            return true;
        var (dx, dy, dw, dh) = Snap(t, x0, top, x1 - x0, h);
        if (dw > 0 && dh > 0)
            FillRect(t, dx, dy, dw, dh, bg);
        return true;
    }

    /// <summary>The background of the nearest ancestor with <c>background-clip: text</c>: a solid colour, or a gradient with its
    /// tile in the ancestor's layer space.</summary>
    private sealed class ClipTextBg
    {
        public CColor color; public Gradient? grad; public LayoutBox box = null!; public (float x, float y, float w, float h) tile; public ComputedStyle cs = null!;
        // the gradient set up for the last glyph box (the same for every glyph of a text box)
        public LayoutBox? forBox; public bool forDevice, ok; public int kind; public (float a, float b, float c, float d) q;
        public float row, t0, t1, rx, ry, rw, rh;
    }
    private static ClipTextBg? _glyphGrad;

    private static ClipTextBg? ClipTextBackground(LayoutBox t)
    {
        int depth = 0;
        for (var a = t.Parent; a != null && depth < 12; a = a.Parent, depth++)
        {
            var layers = a.Style.Background;
            if (layers.Length == 0 || layers[^1].Clip != BgBox.Text)
                continue;
            var cs = a.Style;
            var r = new ClipTextBg { box = a, cs = cs, color = Col(cs.BackgroundColor, cs) };
            // the top-most gradient layer (images through text are not supported: the colour shows instead)
            for (int k = 0; k < layers.Length; k++)
            if (layers[k].Image is Gradient g)
            {
                r.grad = g;
                break;
            }
            if (r.grad == null && r.color.IsTransparent)
                return null;
            var L = layers[^1];
            float bl = a.BorderL, bt = a.BorderT, br = a.BorderR, bb = a.BorderB;
            // [dom-text] an inline box: its fragments' union is the box the background is positioned in (Chrome, slice)
            float ox = 0, oy = 0, aw = a.W, ah = a.H;
            if (a.Kind == BoxKind.Inline && a.Fragments is { Count: > 0 } frs)
            {
                float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                foreach (var fr in frs)
                {
                    x0 = MathF.Min(x0, fr.X);
                    y0 = MathF.Min(y0, fr.Y);
                    x1 = MathF.Max(x1, fr.X + fr.W);
                    y1 = MathF.Max(y1, fr.Y + fr.H);
                }
                ox = x0;
                oy = y0;
                aw = x1 - x0;
                ah = y1 - y0;
            }
            (float, float, float, float) area = L.Origin switch
            {
                BgBox.BorderBox => (ox, oy, aw, ah),
                BgBox.ContentBox => (ox + bl + a.PadL, oy + bt + a.PadT, aw - bl - br - a.PadL - a.PadR, ah - bt - bb - a.PadT - a.PadB),
                _ => (ox + bl, oy + bt, aw - bl - br, ah - bt - bb),
            };
            r.tile = Snap(a, area.Item1, area.Item2, area.Item3, area.Item4);
            return r;
        }
        return null;
    }

    /// <summary>Set up a glyph instance to show the clip-text gradient: the tile mapped into the glyph's space.</summary>
    private static void GlyphGradient(ref DomGpu.Inst g, LayoutBox glyphBox, bool device)
    {
        var ct = _glyphGrad!;
        if (!ReferenceEquals(ct.forBox, glyphBox) || ct.forDevice != device)
        {
            var (tx, ty, tw, th) = ct.tile;
            // into device space (axis-aligned glyphs) or into the glyph box's layer space
            var m = device ? ct.box.PL : glyphBox.PL.Invert() * ct.box.PL;
            var (x0, y0) = m.Map(tx, ty);
            var (x1, y1) = m.Map(tx + tw, ty + th);
            ct.rx = MathF.Min(x0, x1);
            ct.ry = MathF.Min(y0, y1);
            ct.rw = MathF.Abs(x1 - x0);
            ct.rh = MathF.Abs(y1 - y0);
            ct.ok = GradientSetup(ct.grad!, ct.cs, ct.rw, ct.rh, out ct.kind, out ct.q, out ct.row, out ct.t0, out ct.t1);
            ct.forBox = glyphBox;
            ct.forDevice = device;
        }
        if (!ct.ok)
            return;
        g.Flags = 8 | ((ct.kind & 3) << 4) | (ct.grad!.Repeating ? 64 : 0) | (int)g.Flags & 3;
        g.Rx0 = ct.rx;
        g.Rx1 = ct.ry;
        g.Rx2 = ct.rw;
        g.Rx3 = ct.rh;
        g.Q0 = ct.q.a;
        g.Q1 = ct.q.b;
        g.Q2 = ct.q.c;
        g.Q3 = ct.q.d;
        g.S0 = ct.row;
        g.S1 = ct.t0;
        g.S2 = ct.t1;
    }

    private static void Ellipsis(LayoutBox t, in Fragment f, ComputedStyle cs, CColor color, float dx, float dy, float blur)
    {
        var ell = TextShaper.Shape("…", f.Font!, cs.LetterSpacing, 0, true);
        float x = f.X + f.Shaped!.Span(f.Start, f.EllipsisAt > 0 ? f.EllipsisAt : f.End);
        Glyphs(t, ell, 0, ell.Count, f.Font!, x + dx, f.Baseline + dy, color, blur);
    }

    private static void Decorations(LayoutBox t, Fragment f, TextDeco deco, ComputedStyle ds, ComputedStyle cs, float selX0 = 0, float selX1 = 0, CColor selColor = default)
    {
        var c = ds.TextDecorationColor.Current ? cs.Color : ds.TextDecorationColor;
        // a line without a colour of its own takes the colour of the letters' outline, if they have one
        if (DOM.newerBrowserRules && ds.TextDecorationColor.Current && ds.TextStrokeWidth > 0)
        {
            var outline = Col(ds.TextStrokeColor, ds);
            if (!outline.IsTransparent)
                c = outline;
        }
        var font = f.Font!;
        float thick = ds.TextDecorationThickness > 0 ? ds.TextDecorationThickness : MathF.Max(1, font.Size / 16f);
        float w = f.W;
        void Seg(float sx, float sw, float y, CColor col)
        {
            if (col.IsTransparent || sw <= 0)
                return;
            var (x0, y0, ww, hh) = Snap(t, sx, y, sw, thick);
            if (hh < 1)
                hh = 1;
            if (ww <= 0)
                return;
            ref var i = ref Inst(t, DomGpu.KFill, DomGpu.FSolid, x0, y0, ww, hh);
            i.C0 = DomGpu.Pack(col);
        }
        void Line(float y)
        {
            // [dom-text] the decoration of selected text takes the highlight's colour (Blink's highlight painter)
            if (selX1 > selX0)
            {
                float a = MathF.Max(f.X, selX0), b = MathF.Min(f.X + w, selX1);
                Seg(f.X, a - f.X, y, c);
                Seg(a, b - a, y, selColor);
                Seg(b, f.X + w - b, y, c);
                return;
            }
            Seg(f.X, w, y, c);
        }
        // [dom-text] text-decoration-style (dotted / dashed / double / wavy) and text-underline-offset
        var style = ds.TextDecorationStyle;
        bool wavy = ds.TextDecorationWavy;
        void Styled(float y, bool underline)
        {
            if (wavy)
            {
                Wavy(t, f, y, thick, c, selX0, selX1, selColor);
                return;
            }
            switch (style)
            {
                case BorderStyle.Double:
                    Line(y);
                    Line(underline ? y + thick * 2 : y - thick * 2);
                    break;
                case BorderStyle.Dotted:
                case BorderStyle.Dashed:
                    {
                        float dash = style == BorderStyle.Dotted ? thick : thick * 3, gap = dash;
                        for (float x = f.X; x < f.X + w; x += dash + gap)
                        {
                            float len = MathF.Min(dash, f.X + w - x);
                            bool sel = selX1 > selX0 && x + len / 2 >= selX0 && x + len / 2 < selX1;
                            Seg(x, len, y, sel ? selColor : c);
                        }
                        break;
                    }
                default:
                    Line(y);
                    break;
            }
        }
        float uoff = float.IsNaN(cs.TextUnderlineOffset) ? 0 : cs.TextUnderlineOffset;
        if ((deco & TextDeco.Underline) != 0)
            Styled(f.Baseline + MathF.Max(1, MathF.Round(font.Descent * 0.45f)) + uoff, true);
        if ((deco & TextDeco.Overline) != 0)
            Styled(f.Baseline - font.Ascent, false);
        if ((deco & TextDeco.LineThrough) != 0)
            Styled(f.Baseline - font.XHeight / 2 - thick / 2, false);
    }

    /// <summary>[dom-text] A wavy decoration: a sine of wavelength 4·thickness (min 4 px) and amplitude thickness (min 1 px), drawn as
    /// short solid segments.</summary>
    private static void Wavy(LayoutBox t, in Fragment f, float y, float thick, CColor c, float selX0, float selX1, CColor selColor)
    {
        float amp = MathF.Max(1, thick), wl = MathF.Max(4, thick * 4) * 1.5f, step = 0.5f;
        float w = f.W;
        for (float x = 0; x < w; x += step)
        {
            float yy = y + amp + amp * MathF.Sin((x / wl) * MathF.Tau);
            float ax = f.X + x;
            bool sel = selX1 > selX0 && ax >= selX0 && ax < selX1;
            var col = sel ? selColor : c;
            if (col.IsTransparent)
                continue;
            var (x0, y0, ww, hh) = NoSnap(t, ax, yy - thick / 2, MathF.Min(step, w - x), thick);
            ref var i = ref Inst(t, DomGpu.KFill, DomGpu.FSolid, x0, y0, ww, MathF.Max(hh, 1));
            i.C0 = DomGpu.Pack(col);
        }
    }

    private static bool UnderWillChangeTransform(LayoutBox b)
    {
        bool nearest = true;
        for (var p = b; p != null; p = p.Parent)
            if (p.Style.HasTransform && p.Kind is not (BoxKind.Inline or BoxKind.Text))
            {
                if (nearest && p.Style.WillChangeTransform)
                    return true;
                nearest = false;
                // [scroll] a transform animating now (a pulsing button, a zooming badge): Chrome rasters such content at a fixed
                // scale and resamples it. Exact-size glyphs were new rasters at every frame — the glyph atlas filled and restarted
                // about once a second on Glimmer's lobby (every glyph on screen rastered again: 30–100 ms hitches)
                if (!_animTextExact && p.Element is { } e && Css.Animations.TransformAnimating(e, DOM.Now))
                    return true;
            }
        return false;
    }
    /// <summary>Env BDV_DOM_ANIMTEXTEXACT=1: text under an animating transform rastered at its exact scale every frame (A/B).</summary>
    private static readonly bool _animTextExact = Environment.GetEnvironmentVariable("BDV_DOM_ANIMTEXTEXACT") == "1";

    /// <summary>Emit the glyphs [start, end) of a shaped run; (x, baseline) in the box's coordinates (CSS px).</summary>
    internal static void Glyphs(LayoutBox b, ShapedText st, int start, int end, FontInfo font, float x, float baseline, CColor color, float blurSigma,
                                float strokeCss = 0, bool strokeBand = false, float x0 = float.NaN)
    {
        if (color.IsTransparent || end <= start)
            return;
        var m = b.PL;
        // axis-aligned layers (translate / scale, e.g. a UI scaled with transform: scale()): glyphs snap in DEVICE space like
        // Skia does with the CTM (baseline to whole pixels, x to quarter pixels); other transforms draw in layer space
        bool axis = m.B == 0 && m.C == 0 && m.A > 0 && m.D > 0;
        float k = axis ? m.D : MathF.Sqrt(MathF.Abs(m.Det));
        // text in a will-change: transform layer whose scale changes (pop-in numbers, zooming labels): rasterise at a
        // coarse scale (quarter octaves) and scale the glyph quads, instead of new glyph rasters every frame
        float rk = k, fix = 1;
        if (k != 1 && UnderWillChangeTransform(b))
        {
            rk = MathF.Pow(2, MathF.Round(MathF.Log2(MathF.Max(k, 1e-3f)) * 4) / 4);
            fix = k / rk;
        }
        float rasterSize = font.Size * _dpr * rk;
        if (rasterSize * fix < 0.5f)
            return;
        uint pc = DomGpu.Pack(color);
        int gammaLevel = BdvEngine.CanvasRaster.TextGamma.Level(color.R, color.G, color.B);
        float baseX = (b.POx + x) * _dpr, baseY = (b.POy + baseline) * _dpr;
        float sx = axis ? m.A : 1, ox = axis ? m.E : 0;
        float by = axis ? R(m.D * baseY + m.F) : baseY;
        float x0s = float.IsNaN(x0) ? st.X[start] : x0;   // [dom-text] (a sub-range of a fragment: the fragment's own origin)
        for (int i = start; i < end; i++)
        {
            int glyph = st.Glyph[i];
            var face = st.Face[i];
            if (glyph == 0 || face == null)
                continue;
            int cp = st.Cp[i];
            if (cp == ' ' || cp == 0xA0 || cp == '\t')
                continue;
            float pen = baseX + (st.X[i] - x0s + (st.OffX?[i] ?? 0)) * _dpr;
            int sub = 0;
            float ix;
            if (!axis)
                ix = pen;
            else
            {
                float qv = MathF.Floor((sx * pen + ox) * 4 + 0.5f) / 4;
                ix = MathF.Floor(qv);
                sub = (int)((qv - ix) * 4);
            }
            if (fix != 1 && axis)
            {
                ix = sx * pen + ox;
                sub = 0;
            }   // scaled quads: no whole-pixel / subpixel-variant snapping
            if (st.EmojiSide is { } esd && esd[i] > 0)
            {
                // [dom-text] colour emoji (the text colour's alpha fades it, as Skia's paint alpha does); a text-shadow pass draws its
                // silhouette in the shadow colour, blurred (as Chrome); stroke passes draw nothing
                if (strokeCss <= 0)
                    ColorGlyph(b, face, glyph, esd[i], pen, axis, sx, ox, by, rk, fix, color.Current ? 1 : color.A, _shadowPass ? color : null, blurSigma);
                continue;
            }
            float gs = st.Scale?[i] ?? 1;   // [small-caps] synthesised small capitals
            if (!GlyphAtlas.TryGet(face, glyph, cp, rasterSize * gs, sub, font.SynthBold, font.SynthItalic, blurSigma * _dpr * rk, out var slot,
                                   strokeCss * _dpr * rk, strokeBand, !b.Style.FontSmoothingAA))
                continue;
            float inv = axis ? fix : 1 / rk;
            // atlas faces are Chrome's rendered coverage already (its text contrast included): no second contrast curve
            int gl = blurSigma > 0 || strokeCss > 0 || (face is AtlasFontFace && !_atlasGamma) ? 0 : gammaLevel;   // ([dom-text] strokes are paths: no text contrast)
            float gy = st.OffY == null || st.OffY[i] == 0 ? by : by + (axis ? R(st.OffY[i] * _dpr * m.D) : st.OffY[i] * _dpr);   // [dom-text] GPOS mark placement
            ref var g = ref Inst(b, DomGpu.KGlyph, gl, ix + slot.Left * inv, gy + slot.Top * inv, slot.W * inv, slot.H * inv, device: axis);
            float S = GlyphAtlas.Size;
            g.P0 = slot.X / S;
            g.P1 = slot.Y / S;
            g.P2 = (slot.X + slot.W) / S;
            g.P3 = (slot.Y + slot.H) / S;
            g.C0 = pc;
            if (_glyphGrad != null)
                GlyphGradient(ref g, b, axis);
        }
    }

    /// <summary>[dom-text] A colour emoji: its sbix bitmap (the strike for the device size) drawn as an image of side
    /// <paramref name="sideCss"/> CSS px whose bottom sits <see cref="ColorGlyphs.DropForSide"/> below the baseline (Chrome / CoreText).</summary>
    [ThreadStatic] private static bool _shadowPass;   // [dom-text] Glyphs is drawing a text-shadow

    private static void ColorGlyph(LayoutBox b, FontFace face, int glyph, float sideCss, float pen, bool axis, float sx, float ox, float by, float rk, float fix, float alpha,
                                   CColor? shadow = null, float blurCss = 0)
    {
        float side = sideCss * _dpr * (axis ? sx : rk);
        float drop = ColorGlyphs.DropForSide(side);
        float x, y1;
        if (axis)
        {
            x = MathF.Round(sx * pen + ox);
            y1 = by + MathF.Ceiling(drop - 0.5f);
            side = MathF.Floor(side + 0.5f);
        }   // whole pixels, like Chrome
        else
        {
            x = pen;
            y1 = by + drop;
        }
        float y0 = y1 - side;
        var bm = ColorGlyphs.Bitmap(face, glyph, side);
        if (bm is not { } bmp)
            return;
        var src = bmp.cv;
        float pad = 0;
        if (shadow is { } sc)
        {
            // the bitmap's silhouette in the shadow colour, blurred by the shadow's sigma (device px); the colour carries the alpha
            float sigma = blurCss * _dpr * (axis ? sx : rk);
            var sil = ColorGlyphs.Silhouette(src, (int)MathF.Round(side), sc.ToString(), sigma);
            if (sil is not { } sl)
                return;
            src = sl.cv;
            pad = sl.pad;
            alpha = 1;
        }
        var tex = TextureCache.For(src);
        if (tex == null)
            return;
        float qx = x - pad, qy = y0 - pad, qs = side + 2 * pad;
        ref var i = ref Inst(b, DomGpu.KFill, DomGpu.FImage, qx, qy, qs, qs, tex: tex, device: axis);
        i.P0 = qx;
        i.P1 = qy;
        i.P2 = qs;
        i.P3 = qs;
        i.Q0 = 0;
        i.Q1 = 0;
        i.Q2 = 1;
        i.Q3 = 1;
        i.Alpha *= alpha;
    }

    // ── replaced content ───────────────────────────────────────────────────────────

    private sealed class SvgCache
    {
        public int Version = -1; public SvgDoc? Doc;
        public int BoundsVersion = -1; public float BoundsW, BoundsH; public (float x0, float y0, float x1, float y1)? Bounds;
    }
    private static readonly ConditionalWeakTable<Element, SvgCache> _svg = new();

    private static void PaintReplaced(LayoutBox b)
    {
        var e = b.Element;
        var cs = b.Style;
        if (e == null || cs.Visibility != Visibility.Visible || Clipped(b))
            return;
        float cx = b.BorderL + b.PadL, cy = b.BorderT + b.PadT, cw = b.ContentW, ch = b.ContentH;
        if (cw <= 0 || ch <= 0)
            return;
        var content = Snap(b, cx, cy, cw, ch);
        float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
        switch (e)
        {
            case HTMLImageElement img:
                {
                    var res = img._res;
                    if (res == null || res.Failed || res.Width <= 0)
                        return;
                    DrawImage(b, res, null, content, res.Width, res.Height, k);
                    break;
                }
            case HTMLCanvasElement { _surface: { } surface } ce:
                // [web] a WebGL renderer's window canvas / [dom-gpu] a GPU canvas: its texture in paint order (Painter.GpuCanvas.cs)
                PaintSurface(b, ce, surface, content);
                break;
            case HTMLCanvasElement ce when ce._canvas.GpuSurface is { } gpu2d:
                // [perf-canvas] a 2D canvas drawn on the GPU (Canvas2D GPU raster): its render texture, like a GPU canvas
                PaintSurface(b, ce, gpu2d, content);
                break;
            case HTMLCanvasElement ce:
                {
                    var c = ce._canvas;
                    _liveCanvases[b] = (c, c.ContentVersion);   // repainted when the canvas is drawn on
                    if (c.Width <= 0 || c.Height <= 0)
                        return;
                    DrawImage(b, null, c, content, c.Width, c.Height, k);
                    break;
                }
            case SVGSVGElement svg:
                {
                    var (doc, ox, oy, vw, vh, pw, ph) = SvgGeometry(svg, cs, content, k);
                    if (doc.HasSmil)
                        SvgSmil.Register(svg);
                    var canvas = SvgCanvas(svg, doc, pw, ph, cs, ox, oy, vw, vh);
                    float rx = content.x - ox / k, ry = content.y - oy / k, rw = pw / k, rh = ph / k;
                    if (ox == 0 && oy == 0 && pw == vw && ph == vh)
                    {
                        rx = content.x;
                        ry = content.y;
                        rw = content.w;
                        rh = content.h;
                    }
                    long ut0 = Prof.T();
                    var tex = TextureCache.For(canvas, mips: SvgMips(b, content, ox, oy, pw, ph, vw, vh, k));   // [perf-dom] (perf-mem) no eager mip chain
                    Prof.Add("paint.svgUpload", ut0);
                    if (tex == null)
                        return;
                    ref var i = ref Inst(b, DomGpu.KFill, DomGpu.FImage, rx, ry, rw, rh, contentClip: false, tex: tex);
                    i.P0 = rx;
                    i.P1 = ry;
                    i.P2 = rw;
                    i.P3 = rh;
                    i.Q0 = 0;
                    i.Q1 = 0;
                    i.Q2 = 1;
                    i.Q3 = 1;
                    break;
                }
            case HTMLWebViewElement wv:
                PaintWebView(b, wv, content);
                break;   // [web-view] Painter.WebView.cs
            case HTMLInputElement input:
                Controls.PaintInput(b, input, content);
                break;
            case HTMLSelectElement sel:
                Controls.PaintSelect(b, sel, content);
                break;
            case HTMLTextAreaElement ta:
                Controls.PaintTextArea(b, ta, content);
                break;
        }
    }

    /// <summary>The snapshot of an inline &lt;svg&gt; (brought up to date) and its raster geometry: overflow: visible content
    /// outside the viewport shows — the raster grows to the content's paint bounds (each side by at most the viewport's own
    /// size).</summary>
    private static (SvgDoc doc, int ox, int oy, int vw, int vh, int pw, int ph) SvgGeometry(SVGSVGElement svg, ComputedStyle cs, (float x, float y, float w, float h) content, float k)
    {
        var cache = _svg.GetOrCreateValue(svg);
        if (cache.Version != svg._svgVersion || cache.Doc == null)
        {
            long st0 = Prof.T();
            cache.Doc = SvgDoc.FromRoot(SvgDoc.FromDom(svg, cache.Doc?.Root));   // [perf-dom] unchanged elements' nodes reused
            cache.Version = svg._svgVersion;
            Prof.Add("paint.svgSnapshot", st0);
        }
        float ex0 = 0, ey0 = 0, ex1 = 0, ey1 = 0;
        if (cs.OverflowX == Overflow.Visible || cs.OverflowY == Overflow.Visible)
        {
            if (cache.BoundsVersion != cache.Version || cache.BoundsW != content.w || cache.BoundsH != content.h)
            {
                cache.Bounds = SvgRaster.PaintBounds(cache.Doc, content.w, content.h);
                cache.BoundsVersion = cache.Version;
                cache.BoundsW = content.w;
                cache.BoundsH = content.h;
            }
            if (cache.Bounds is { } pb)
            {
                if (cs.OverflowX == Overflow.Visible)
                {
                    ex0 = Math.Clamp(MathF.Ceiling(-pb.x0), 0, content.w);
                    ex1 = Math.Clamp(MathF.Ceiling(pb.x1 - content.w), 0, content.w);
                }
                if (cs.OverflowY == Overflow.Visible)
                {
                    ey0 = Math.Clamp(MathF.Ceiling(-pb.y0), 0, content.h);
                    ey1 = Math.Clamp(MathF.Ceiling(pb.y1 - content.h), 0, content.h);
                }
            }
        }
        int ox = (int)MathF.Ceiling(ex0 * k), oy = (int)MathF.Ceiling(ey0 * k);
        int vw = (int)MathF.Ceiling(content.w * k), vh = (int)MathF.Ceiling(content.h * k);
        int pw = vw + ox + (int)MathF.Ceiling(ex1 * k), ph = vh + oy + (int)MathF.Ceiling(ey1 * k);
        return (cache.Doc, ox, oy, vw, vh, pw, ph);
    }

    // [perf-dom] inline <svg>s whose content changed (not their size): their raster is brought up to date in place before the
    // frame is built — like a canvas' pixels, the texture changes and the display list does not (no repaint of the unit
    // around it; the damage follows the texture's upload stamp)
    private static readonly HashSet<LayoutBox> _svgLive = new();
    private static readonly List<LayoutBox> _svgLiveScratch = new();

    /// <summary>The content of the &lt;svg&gt; of box <paramref name="b"/> changed (its size did not): false = repaint it.</summary>
    internal static bool SvgContentChanged(LayoutBox? b)
    {
        if (b == null || DebugFullRepaint || !b.Rendered)
            return false;
        _svgLive.Add(b);
        return true;
    }

    /// <summary>Re-raster the &lt;svg&gt; of <paramref name="b"/> into its texture when the instance it is drawn with stays the same.</summary>
    private static bool RefreshSvg(LayoutBox b)
    {
        if (b.PaintDirty || !b.Rendered || b.Element is not SVGSVGElement svg || !svg._connected)
            return false;
        if (!_svgRaster.TryGetValue(svg, out var rc) || rc.Canvas == null)
            return false;
        var cs = b.Style;
        if (cs.Visibility != Visibility.Visible || Clipped(b))
            return false;
        float cx = b.BorderL + b.PadL, cy = b.BorderT + b.PadT, cw = b.ContentW, ch = b.ContentH;
        if (cw <= 0 || ch <= 0)
            return false;
        var content = Snap(b, cx, cy, cw, ch);
        float k = MathF.Sqrt(MathF.Abs(b.PL.Det));
        var (doc, ox, oy, vw, vh, pw, ph) = SvgGeometry(svg, cs, content, k);
        if (doc.HasSmil || pw != rc.W || ph != rc.H || ox != rc.OX || oy != rc.OY || vw != rc.VW || vh != rc.VH)
            return false;
        var canvas = SvgCanvas(svg, doc, pw, ph, cs, ox, oy, vw, vh);
        if (!ReferenceEquals(canvas, rc.Canvas))
            return false;
        long ut0 = Prof.T();
        TextureCache.For(canvas, mips: SvgMips(b, content, ox, oy, pw, ph, vw, vh, k));
        Prof.Add("paint.svgUpload", ut0);
        Prof.Count("paint.svgRefreshed");
        return true;
    }

    /// <summary>[perf-dom] Is an inline &lt;svg&gt;'s raster (pw×ph device px) drawn shrunk (then it samples its mip chain).</summary>
    private static bool SvgMips(LayoutBox b, (float x, float y, float w, float h) content, int ox, int oy, int pw, int ph, int vw, int vh, float k)
    {
        float rw = pw / k, rh = ph / k;
        if (ox == 0 && oy == 0 && pw == vw && ph == vh)
        {
            rw = content.w;
            rh = content.h;
        }
        return Minified(b.PL, rw, rh, pw, ph);
    }

    private sealed class SvgRasterCache
    {
        public int Version = -1, W, H, OX, OY, VW, VH; public Canvas2D? Canvas; public string? Color; public double Time = double.NaN; public SvgDoc? Doc;
    }
    /// <summary>Env BDV_DOM_SVGFULL=1: every SVG change re-rasters the whole &lt;svg&gt; (A/B).</summary>
    private static readonly bool _svgFull = Environment.GetEnvironmentVariable("BDV_DOM_SVGFULL") == "1";
    private static readonly ConditionalWeakTable<Element, SvgRasterCache> _svgRaster = new();

    /// <summary>The raster of an inline &lt;svg&gt;: <paramref name="w"/>×<paramref name="h"/> px with the viewport
    /// (<paramref name="vw"/>×<paramref name="vh"/>) at (<paramref name="ox"/>, <paramref name="oy"/>) — overflow: visible
    /// content around it.</summary>
    private static Canvas2D SvgCanvas(SVGSVGElement svg, SvgDoc doc, int w, int h, ComputedStyle cs, int ox = 0, int oy = 0, int vw = -1, int vh = -1)
    {
        var rc = _svgRaster.GetOrCreateValue(svg);
        if (vw < 0)
        {
            vw = w;
            vh = h;
        }
        w = Math.Clamp(w, 1, 4096);
        h = Math.Clamp(h, 1, 4096);
        string color = cs.Color.ToString();
        double time = doc.HasSmil ? svg.SmilTime : 0;
        if (rc.Canvas != null && rc.Version == svg._svgVersion && rc.W == w && rc.H == h && rc.OX == ox && rc.OY == oy && rc.VW == vw && rc.VH == vh
            && rc.Color == color && rc.Time == time)
            return rc.Canvas;
        SvgSmil.Time = time;
        long rt0 = Prof.T();
        // [perf-dom] the same canvas and geometry: re-raster only what changed since the snapshot it shows
        if (!_svgFull && rc.Canvas != null && rc.Doc != null && rc.Canvas.Width == w && rc.Canvas.Height == h && rc.W == w && rc.H == h && rc.OX == ox && rc.OY == oy
            && rc.VW == vw && rc.VH == vh && rc.Color == color && rc.Time == time && !ReferenceEquals(rc.Doc, doc)
            && SvgRaster.DiffDocs(rc.Doc, doc, Affine2.Translation(ox, oy) * SvgRaster.RootMatrixOf(doc.Root, Math.Max(1, vw), Math.Max(1, vh)), w, h) is { } rects
            && rects.Sum(r => r.Area) * 10 < (long)w * h * 6)
        {
            if (rects.Count > 0)
                SvgRaster.RenderDamaged(doc, rc.Canvas, Math.Max(1, vw), Math.Max(1, vh), color, rects, ox, oy);
            Prof.Add("paint.svgRasterPartial", rt0);
        }
        else
        {
            if (rc.Canvas == null || rc.Canvas.Width != w || rc.Canvas.Height != h)
                rc.Canvas = new Canvas2D(w, h);
            else
                rc.Canvas.clearRect(0, 0, w, h);
            rc.Canvas.save();
            if (ox != 0 || oy != 0)
                rc.Canvas.translate(ox, oy);
            SvgRaster.Render(doc, rc.Canvas, Math.Max(1, vw), Math.Max(1, vh), color);
            rc.Canvas.restore();
            Prof.Add("paint.svgRaster", rt0);
        }
        rc.Doc = doc;
        rc.Version = svg._svgVersion;
        rc.W = w;
        rc.H = h;
        rc.OX = ox;
        rc.OY = oy;
        rc.VW = vw;
        rc.VH = vh;
        rc.Color = color;
        rc.Time = time;
        svg._smilShown = time;
        return rc.Canvas;
    }

    /// <summary>An image (resource or live canvas) in the content box with object-fit / object-position.</summary>
    private static void DrawImage(LayoutBox b, ImageResource? res, Canvas2D? canvas, (float x, float y, float w, float h) content, float natW, float natH, float k)
    {
        var cs = b.Style;
        float iw = natW * _dpr, ih = natH * _dpr;
        float dw = content.w, dh = content.h;
        switch (cs.ObjectFit)
        {
            case ObjectFit.Contain:
                {
                    float s = MathF.Min(content.w / iw, content.h / ih);
                    dw = iw * s;
                    dh = ih * s;
                    break;
                }
            case ObjectFit.Cover:
                {
                    float s = MathF.Max(content.w / iw, content.h / ih);
                    dw = iw * s;
                    dh = ih * s;
                    break;
                }
            case ObjectFit.None:
                dw = iw;
                dh = ih;
                break;
            case ObjectFit.ScaleDown:
                {
                    float s = MathF.Min(1, MathF.Min(content.w / iw, content.h / ih));
                    dw = iw * s;
                    dh = ih * s;
                    break;
                }
        }
        float dx = content.x + cs.ObjectPositionX.Resolve((content.w - dw) / _dpr) * _dpr;
        float dy = content.y + cs.ObjectPositionY.Resolve((content.h - dh) / _dpr) * _dpr;
        if (cs.ObjectFit != ObjectFit.Fill)
        {
            dx = R(dx);
            dy = R(dy);
        }
        var px = canvas ?? res!.CanvasFor((int)MathF.Ceiling(dw * k), (int)MathF.Ceiling(dh * k));
        if (px == null)
            return;
        bool nearest = cs.ImageRendering is ImageRendering.Pixelated or ImageRendering.CrispEdges;
        var tex = TextureCache.For(px, mips: !nearest && Minified(b.PL, dw, dh, px.Width, px.Height));
        if (tex == null)
            return;
        int flags = DomGpu.FImage;
        if (nearest)
            flags |= DomGpu.FNearest;
        float fx0 = MathF.Max(content.x, dx), fy0 = MathF.Max(content.y, dy);
        float fx1 = MathF.Min(content.x + content.w, dx + dw), fy1 = MathF.Min(content.y + content.h, dy + dh);
        if (fx1 <= fx0 || fy1 <= fy0)
            return;
        // rounded corners: the image is clipped to the content box with the content edge radii (whatever object-fit leaves
        // uncovered stays transparent: the tile does not repeat)
        bool round = cs.HasBorderRadius;
        if (round)
        {
            fx0 = content.x;
            fy0 = content.y;
            fx1 = content.x + content.w;
            fy1 = content.y + content.h;
        }
        ref var i = ref Inst(b, DomGpu.KFill, flags, fx0, fy0, fx1 - fx0, fy1 - fy0, tex: tex);
        if (round)
            SetRadii(ref i, Inset(Radii(b, b.W, b.H), (b.BorderT + b.PadT) * _dpr, (b.BorderR + b.PadR) * _dpr, (b.BorderB + b.PadB) * _dpr, (b.BorderL + b.PadL) * _dpr));
        i.P0 = dx;
        i.P1 = dy;
        i.P2 = dw;
        i.P3 = dh;
        i.Q0 = 0;
        i.Q1 = 0;
        i.Q2 = 1;
        i.Q3 = 1;
    }

    /// <summary>Would sampling a w×h texture drawn over a dw×dh rect (layer space, device px) under <paramref name="m"/> read its
    /// mip chain: is it shrunk below <see cref="TextureCache.MipScale"/> along some direction (smallest singular value of
    /// the transform)?</summary>
    internal static bool Minified(in Affine2 m, float dw, float dh, int w, int h)
    {
        float s2 = m.A * m.A + m.B * m.B + m.C * m.C + m.D * m.D, det = m.A * m.D - m.B * m.C;
        float smin = MathF.Sqrt(MathF.Max(0, (s2 - MathF.Sqrt(MathF.Max(0, s2 * s2 - 4 * det * det))) * 0.5f));
        return MathF.Min(dw / Math.Max(1, w), dh / Math.Max(1, h)) * smin < TextureCache.MipScale;
    }

    // ── shared emitters for form controls ────────────────────────────────────────

    internal static float Dpr => _dpr;

    internal static void FillRect(LayoutBox b, float x, float y, float w, float h, CColor c, float radius = 0, bool contentClip = false)
    {
        if (c.IsTransparent || w <= 0 || h <= 0)
            return;
        ref var i = ref Inst(b, DomGpu.KFill, DomGpu.FSolid, x, y, w, h, contentClip);
        i.Rx0 = i.Rx1 = i.Rx2 = i.Rx3 = i.Ry0 = i.Ry1 = i.Ry2 = i.Ry3 = radius;
        i.C0 = DomGpu.Pack(c);
    }

    internal static void StrokeRect(LayoutBox b, float x, float y, float w, float h, float width, CColor c, float radius = 0)
    {
        if (c.IsTransparent || w <= 0 || h <= 0)
            return;
        ref var i = ref Inst(b, DomGpu.KBorder, 0, x, y, w, h);
        i.Rx0 = i.Rx1 = i.Rx2 = i.Rx3 = i.Ry0 = i.Ry1 = i.Ry2 = i.Ry3 = radius;
        i.P0 = i.P1 = i.P2 = i.P3 = width;
        uint pc = DomGpu.Pack(c);
        i.C0 = i.C1 = i.C2 = i.C3 = pc;
    }

    internal static void ImageRect(LayoutBox b, Texture tex, float x, float y, float w, float h)
    {
        if (w <= 0 || h <= 0)
            return;
        ref var i = ref Inst(b, DomGpu.KFill, DomGpu.FImage, x, y, w, h, tex: tex);
        i.P0 = x;
        i.P1 = y;
        i.P2 = w;
        i.P3 = h;
        i.Q0 = 0;
        i.Q1 = 0;
        i.Q2 = 1;
        i.Q3 = 1;
    }

    internal static (float x, float y, float w, float h) SnapRect(LayoutBox b, float x, float y, float w, float h) => Snap(b, x, y, w, h);

    /// <summary>A text run clipped to the box's content clip; (x, baseline) in CSS px of the box.</summary>
    internal static void TextRun(LayoutBox b, string text, FontInfo font, ComputedStyle cs, float x, float baseline, CColor color, float clipX0, float clipY0, float clipX1, float clipY1)
    {
        var st = TextShaper.Shape(text, font, cs.LetterSpacing, cs.WordSpacing, !cs.KerningNone, cs.CapsMode);
        // temporarily narrow the box's own clip to the content box (device px)
        float o0 = b.CX0, o1 = b.CY0, o2 = b.CX1, o3 = b.CY1, or = b.CR;
        var (lx0, ly0) = b.PL.Map(clipX0, clipY0);
        var (lx1, ly1) = b.PL.Map(clipX1, clipY1);
        b.CX0 = MathF.Max(o0, MathF.Min(lx0, lx1));
        b.CY0 = MathF.Max(o1, MathF.Min(ly0, ly1));
        b.CX1 = MathF.Min(o2, MathF.Max(lx0, lx1));
        b.CY1 = MathF.Min(o3, MathF.Max(ly0, ly1));
        // the rounded corners of the clip stay where they are: only an arc that still bites the narrowed rect is kept (the
        // radii of a rounded ancestor clip put on the content box cut the field's first letter: Coinvale's log-in e-mail)
        if (or != 0)
            b.CR = ClipRadii.Meet(o0, o1, o2, o3, or, b.CX0, b.CY0, b.CX1, b.CY1, 0);
        Glyphs(b, st, 0, st.Count, font, x, baseline, color, 0);
        b.CX0 = o0;
        b.CY0 = o1;
        b.CX1 = o2;
        b.CY1 = o3;
        b.CR = or;
    }
}
