using Silk.NET.OpenGL;

namespace BdvEngine.Dom.Paint;

// ── [scroll] composited scrolling: the content of a translation node drawn from tiles rastered in the node's space ──
//
// The painter puts the content of a composited scroller (and of a sticky box) in a translation node (Painter.Nodes.cs): its
// instances carry their node-space form, and a scroll changes only the node's offset. Here the root-level runs of a node's
// instances (DisplayList.Node, not NClipped — those are drawn directly) become NodeRun ops: each run is rastered into
// tiles of TileW × TileH device px in the node's space (Chrome's scrolling-contents layer, rastered by tiles) and the tiles
// that show are composited 1:1 at the node's offset, clipped to the node's clip. A scroll composites the same tiles at the
// new offset; tiles exposed by it are rastered when they come within PrefetchPx of the node's visible part, and tiles more
// than KeepPx away are given back. What changed in a run (its instances' node-space hashes / bounds, texture uploads) is
// re-rastered in place, under a scissor, in the tiles it touches — the pixels a full re-raster gives. A tile is a function
// of the run's instances alone (their node-space form, the tile's place in the node), so incremental and full repaints
// draw the same pixels.
internal static partial class DomGpu
{
    private const int TileW = 1024, TileH = 512, PrefetchPx = 256, KeepPx = 512;

    private sealed class NodeRun
    {
        public int Node, Ord, Start, End, N;
        public Damage.Box NB;   // node space: the union of the instances' bounds
        public Damage.Box Clip;   // the node's device clip: the run draws nowhere else
        public readonly List<(int batch, int from, int to)> Parts = new();
        // what is drawn after the run so far (FinalizeOpsCore): the node's own instances in node space, the rest in device px
        public readonly List<Damage.Box> AfterNode = new(), AfterDev = new();
    }
    private static readonly List<NodeRun> _nodeRuns = new();
    private static int _nodeRunCount;
    private static readonly Dictionary<int, int> _nodeOrd = new();
    // the runs a later instance of their node may still join, in draw order (FinalizeOpsCore)
    private static readonly List<NodeRun> _openRuns = new();

    private sealed class TileSet
    {
        public int Seen = -1;
        public readonly Dictionary<(int tx, int ty), Layers.Rt> Tiles = new();
        // what the tiles show: the run's instances (node-space hash, bounds, texture upload stamp) when they were drawn
        public int N, Glyph = -1, Lut = -1, ListVer = -1;
        public ulong[] Hash = Array.Empty<ulong>();
        public Damage.Box[] NB = Array.Empty<Damage.Box>();
        public long[] Stamp = Array.Empty<long>();
        public readonly List<int> Textured = new();   // run positions with a texture
    }
    private static readonly Dictionary<(int node, int ord), TileSet> _tileSets = new();
    private static readonly List<(int node, int ord)> _tileSetsGone = new();
    private static readonly List<Damage.Box> _tileDirty = new();
    private static readonly List<(int tx, int ty)> _tileScratch = new();
    private static int _tilesRastered, _tilesPatched, _tilesShown;

    /// <summary>Instance <paramref name="i"/> is drawn from its node's tiles: node content, not drawn directly, of a live node.</summary>
    private static bool Tileable(DisplayList dl, int i)
    {
        int n = dl.Node[i];
        return n != 0 && (dl.NFlag[i] & DisplayList.NClipped) == 0 && n < dl.NodeCount && dl.Nodes[n].Live && !Exact;
    }

    // Lifting (Chrome's layer squashing with its overlap test): a node's instances between things drawn directly (an
    // animating badge, a live canvas, a layer) would split its content into many runs, each with tiles over the whole
    // viewport. An instance joins its node's latest run instead when it touches nothing drawn after that run (same node:
    // node-space bounds, so the decision holds while the node scrolls; else device bounds): drawing it earlier changes no
    // pixel. Otherwise the run is closed and a new one starts at the end. A backdrop (reads what is under it) closes them all.

    /// <summary>Env BDV_DOM_OPSDUMP=frame: the ops of that frame on the console (debug).</summary>
    private static readonly int _opsDump = int.TryParse(Environment.GetEnvironmentVariable("BDV_DOM_OPSDUMP"), out int od) ? od : -1;
    /// <summary>Env BDV_DOM_RUNLOG=1: the ops whenever the number of node runs changes (debug).</summary>
    private static readonly bool _runLog = Environment.GetEnvironmentVariable("BDV_DOM_RUNLOG") == "1";
    private static int _lastRunCount = -1;
    /// <summary>Env BDV_DOM_NOLIFT=1: a node run ends at anything drawn after it (A/B).</summary>
    private static readonly bool _noLift = Environment.GetEnvironmentVariable("BDV_DOM_NOLIFT") == "1";
    /// <summary>Env BDV_DOM_TILEFRESH=1: every tile rastered afresh every frame (A/B; BDV_DOM_FULLPAINT=1 does it too).</summary>
    private static readonly bool _tileFresh = Environment.GetEnvironmentVariable("BDV_DOM_TILEFRESH") == "1";

    /// <summary>FinalizeOpsCore: the runs start again.</summary>
    private static void ResetNodeRuns()
    {
        _nodeRunCount = 0;
        _nodeOrd.Clear();
        _openRuns.Clear();
        if (_splitAt.Count > 4096)
        {
            _splitGone.Clear();
            foreach (var (k, f) in _splitAt)
            if (_cacheFrame - f > SplitKeep)
                _splitGone.Add(k);
            foreach (var k in _splitGone)
                _splitAt.Remove(k);
        }
    }
    // where a node's content was split into a new run (node, the first instance's hash) and when that was last needed
    private static readonly Dictionary<(int node, ulong hash), int> _splitAt = new();
    private static readonly List<(int node, ulong hash)> _splitGone = new();
    private const int SplitKeep = 600;

    /// <summary>FinalizeOpsCore: root-level instances [from, to) of batch <paramref name="batch"/>, all tileable, go into
    /// their node's runs (joining the latest one when nothing drawn after it touches them).</summary>
    private static void AddNodeInstances(DisplayList dl, int batch, int from, int to, int fbW, int fbH)
    {
        for (int i = from; i < to; i++)
        {
            int node = dl.Node[i];
            NodeRun? r = null;
            int at = -1;
            for (int k = _openRuns.Count - 1; k >= 0; k--)
            if (_openRuns[k].Node == node)
            {
                r = _openRuns[k];
                at = k;
                break;
            }
            if (r != null)
            {
                bool split = Touches(r, dl, i) || i >= _cutHint && r.Start < _cutHint;
                // a split stays a while after it was last needed (an animating neighbour — a rotating disc, a pulsing tag —
                // touches the next content at some phases only: the runs would merge and split again, each time with new
                // tile sets rastered whole)
                if (split)
                    _splitAt[(node, dl.Hash[i])] = _cacheFrame;
                else if (_splitAt.Count > 0 && _splitAt.TryGetValue((node, dl.Hash[i]), out int f) && _cacheFrame - f <= SplitKeep && !_noLift)
                    split = true;
                if (split)
                {
                    _openRuns.RemoveAt(at);
                    r = null;
                }
            }
            if (r == null)
            {
                FlushRun(dl, fbW, fbH);   // (the static run before it is drawn first)
                if (_nodeRunCount == _nodeRuns.Count)
                    _nodeRuns.Add(new NodeRun());
                r = _nodeRuns[_nodeRunCount];
                r.Node = node;
                r.Parts.Clear();
                r.Start = i;
                r.N = 0;
                r.NB = default;
                r.AfterNode.Clear();
                r.AfterDev.Clear();
                r.Clip = dl.Nodes[node].ClipBox;
                r.Ord = _nodeOrd.TryGetValue(node, out int o) ? o : 0;
                _nodeOrd[node] = r.Ord + 1;
                _fops.Add(new Op(OpKind.NodeRun, _nodeRunCount++));
                _openRuns.Add(r);
                at = _openRuns.Count - 1;
                Prof.Count("gpu.nodeRuns");
            }
            (int batch, int from, int to) last = r.Parts.Count > 0 ? r.Parts[^1] : (-1, -1, -1);
            if (last.batch == batch && last.to == i)
                r.Parts[^1] = (batch, last.from, i + 1);
            else
                r.Parts.Add((batch, i, i + 1));
            r.End = i + 1;
            r.N++;
            r.NB = r.NB.Union(dl.NBounds[i]);
            // drawn after the runs opened before its own
            for (int k = 0; k < at; k++)
                After(_openRuns[k], dl, i);
        }
    }

    /// <summary>FinalizeOpsCore: root-level instance <paramref name="i"/> is drawn directly (after every open run).</summary>
    private static void DrawnAfterRuns(DisplayList dl, int i)
    {
        foreach (var r in _openRuns)
            After(r, dl, i);
    }

    /// <summary>FinalizeOpsCore: a root-level layer / anything over device rect <paramref name="b"/> is drawn after every open run.</summary>
    private static void DrawnAfterRuns(in Damage.Box b)
    {
        if (b.Empty)
            return;
        foreach (var r in _openRuns)
            AddAfterDev(r, b);
    }

    /// <summary>FinalizeOpsCore: nothing later joins an open run (a backdrop reads what was drawn before it).</summary>
    private static void CloseNodeRuns() => _openRuns.Clear();

    private static void After(NodeRun r, DisplayList dl, int i)
    {
        if (dl.Node[i] == r.Node)
            AddAfter(r.AfterNode, dl.NBounds[i]);
        else
            AddAfterDev(r, dl.Bounds[i]);
    }

    /// <summary>A device box drawn after run <paramref name="r"/>: only its part within the node's clip counts (the run's
    /// tiles are composited nowhere else) — what is drawn beside a scroller never splits its runs, and costs nothing here.</summary>
    private static void AddAfterDev(NodeRun r, in Damage.Box b)
    {
        if (b.Empty)
            return;
        var c = r.Clip;
        var g = new Damage.Box(Math.Max(b.X0, c.X0 - 2), Math.Max(b.Y0, c.Y0 - 2), Math.Min(b.X1, c.X1 + 2), Math.Min(b.Y1, c.Y1 + 2));
        if (g.Empty)
            return;
        AddAfter(r.AfterDev, g);
    }

    private static void AddAfter(List<Damage.Box> l, in Damage.Box b)
    {
        if (b.Empty)
            return;
        var g = new Damage.Box(b.X0 - 2, b.Y0 - 2, b.X1 + 2, b.Y1 + 2);   // (antialiasing fringes)
        if (l.Count > 0 && l[^1].Intersects(g))
        {
            l[^1] = l[^1].Union(g);
            return;
        }
        if (l.Count < 64)
        {
            l.Add(g);
            return;
        }
        // many: merged into the box that grows least
        int best = 0;
        long grow = long.MaxValue;
        for (int k = 0; k < l.Count; k++)
        {
            long d = l[k].Union(g).Area - l[k].Area;
            if (d < grow)
            {
                grow = d;
                best = k;
            }
        }
        l[best] = l[best].Union(g);
    }

    /// <summary>Does instance <paramref name="i"/> touch what was drawn after run <paramref name="r"/>?</summary>
    private static bool Touches(NodeRun r, DisplayList dl, int i)
    {
        if (_noLift)
            return r.AfterNode.Count > 0 || r.AfterDev.Count > 0;
        if (r.AfterNode.Count > 0)
        {
            var nb = dl.NBounds[i];
            if (!nb.Empty)
            foreach (var a in r.AfterNode)
            if (a.Intersects(nb))
                return true;
        }
        if (r.AfterDev.Count > 0)
        {
            var db = dl.Bounds[i];
            if (!db.Empty)
            foreach (var a in r.AfterDev)
            if (a.Intersects(db))
                return true;
        }
        return false;
    }

    /// <summary>The device px a node run can show: its bounds at the node's offset, within the node's clip.</summary>
    private static Damage.Box NodeRunBox(DisplayList dl, NodeRun r)
    {
        ref var nd = ref dl.Nodes[r.Node];
        if (r.NB.Empty)
            return default;
        int ox = (int)nd.OffX, oy = (int)nd.OffY;
        return new Damage.Box(r.NB.X0 + ox, r.NB.Y0 + oy, r.NB.X1 + ox, r.NB.Y1 + oy).Intersect(nd.ClipBox);
    }

    /// <summary>Draw a node run: bring the tiles near the node's visible part up to date (rastered / patched in node space),
    /// then composite the visible ones at the node's offset, within its clip.</summary>
    private static void DrawNodeRun(GfxContext gl, Shader sh, DisplayList dl, NodeRun r, int rootFbo, int fbW, int fbH, int rvx, int rvy, int rvw, int rvh)
    {
        ref var nd = ref dl.Nodes[r.Node];
        var key = (r.Node, r.Ord);
        if (!_tileSets.TryGetValue(key, out var ts))
        {
            ts = new TileSet();
            _tileSets[key] = ts;
        }
        ts.Seen = _cacheFrame;
        int ox = (int)nd.OffX, oy = (int)nd.OffY;
        var clip = nd.ClipBox.Intersect(new Damage.Box(0, 0, fbW, fbH));
        // what changed in the run since its tiles were drawn (node space)
        // (BDV_DOM_FULLPAINT=1, the gates' reference: every tile rastered afresh every frame)
        long vt = Prof.T();
        bool all = Validate(ts, dl, r);
        Prof.Add("gpu.nodeValidate", vt);
        if (all || Painter.DebugFullRepaint || _tileFresh)
            DropTiles(ts);
        var vis = clip.Empty || r.NB.Empty ? default : new Damage.Box(clip.X0 - ox, clip.Y0 - oy, clip.X1 - ox, clip.Y1 - oy).Intersect(r.NB);
        if (vis.Empty)
        {
            // nothing shows: the tiles the run changed in are given back, the others kept for when it shows again
            if (_tileDirty.Count > 0)
                DropDirty(ts);
            SnapshotRun(ts, dl, r);
            return;
        }
        // tiles kept near the visible part; drawn when they come within the prefetch margin
        TrimTiles(ts, new Damage.Box(vis.X0 - KeepPx, vis.Y0 - KeepPx, vis.X1 + KeepPx, vis.Y1 + KeepPx));
        var want = new Damage.Box(vis.X0 - PrefetchPx, vis.Y0 - PrefetchPx, vis.X1 + PrefetchPx, vis.Y1 + PrefetchPx).Intersect(r.NB);
        int tx0 = FloorDiv(want.X0, TileW), tx1 = FloorDiv(want.X1 - 1, TileW), ty0 = FloorDiv(want.Y0, TileH), ty1 = FloorDiv(want.Y1 - 1, TileH);
        bool bound = false;
        for (int ty = ty0; ty <= ty1; ty++)
            for (int tx = tx0; tx <= tx1; tx++)
            {
                var tb = new Damage.Box(tx * TileW, ty * TileH, (tx + 1) * TileW, (ty + 1) * TileH);
                if (!tb.Intersects(r.NB))
                    continue;
                if (!ts.Tiles.TryGetValue((tx, ty), out var rt))
                {
                    rt = Layers.Acquire(TileW, TileH);
                    ts.Tiles[(tx, ty)] = rt;
                    RasterTile(gl, sh, dl, r, rt, tb, ox, oy, tb);
                    bound = true;
                    _tilesRastered++;
                    Prof.Count("gpu.tilesRastered");
                    continue;
                }
                // patched where the run changed (the rest of the tile is as a full raster would draw it)
                var d = default(Damage.Box);
                foreach (var dr in _tileDirty)
                if (dr.Intersects(tb))
                    d = d.Union(dr.Intersect(tb));
                if (d.Empty)
                    continue;
                RasterTile(gl, sh, dl, r, rt, tb, ox, oy, d);
                bound = true;
                _tilesPatched++;
                Prof.Count("gpu.tilesPatched");
                Prof.Count("gpu.tilesPatchedKpx", d.Area / 1000);
            }
        // tiles kept outside the prefetch area that the run changed in: patched too (they show again on the way back)
        if (_tileDirty.Count > 0)
            foreach (var ((tx, ty), rt) in ts.Tiles)
            {
                if (tx >= tx0 && tx <= tx1 && ty >= ty0 && ty <= ty1)
                    continue;
                var tb = new Damage.Box(tx * TileW, ty * TileH, (tx + 1) * TileW, (ty + 1) * TileH);
                var d = default(Damage.Box);
                foreach (var dr in _tileDirty)
                if (dr.Intersects(tb))
                    d = d.Union(dr.Intersect(tb));
                if (d.Empty)
                    continue;
                RasterTile(gl, sh, dl, r, rt, tb, ox, oy, d);
                bound = true;
                _tilesPatched++;
                Prof.Count("gpu.tilesPatched");
            }
        SnapshotRun(ts, dl, r);
        if (bound)
        {
            ScissorOff(gl);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)rootFbo);
            gl.Viewport(rvx, rvy, (uint)rvw, (uint)rvh);
            Lbl("dom: root");
        }
        // the visible tiles onto the target at the node's offset, within its clip
        if (BdvEngine.Graphics.GpuPassTimes.Lanes)
            Lbl("dom: tiles composite");
        var end = new Inst { Alpha = 1, K0 = nd.C0, K1 = nd.C1, K2 = nd.C2, K3 = nd.C3, Extra = nd.CR };
        // (only where the run has content: a small run in a big tile fills its own bounds, not the tile)
        var has = new Damage.Box(vis.X0 + ox, vis.Y0 + oy, vis.X1 + ox, vis.Y1 + oy);
        bool unit = rvw == fbW && rvh == fbH;
        int vx0 = FloorDiv(vis.X0, TileW), vx1 = FloorDiv(vis.X1 - 1, TileW), vy0 = FloorDiv(vis.Y0, TileH), vy1 = FloorDiv(vis.Y1 - 1, TileH);
        for (int ty = vy0; ty <= vy1; ty++)
            for (int tx = vx0; tx <= vx1; tx++)
            {
                if (!ts.Tiles.TryGetValue((tx, ty), out var rt))
                    continue;
                int dx = tx * TileW + ox, dy = ty * TileH + oy;
                var tb = new Damage.Box(dx, dy, dx + TileW, dy + TileH).Intersect(clip);
                var db = tb.Intersect(has);
                if (db.Empty)
                    continue;
                if (_dmgMode)
                {
                    foreach (var dr in _dmg.Rects)
                        if (dr.Intersects(db))
                        {
                            ScissorOn(gl, dr.Intersect(db));
                            Layers.Present(gl, rt, dx, dy, end, null, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh, fetch: true);
                        }
                    ScissorOff(gl);
                }
                else if (unit && !SameBox(db, tb))
                {
                    ScissorRaw(gl, rvx + db.X0, rvy + fbH - db.Y1, db.X1 - db.X0, db.Y1 - db.Y0);
                    Layers.Present(gl, rt, dx, dy, end, null, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh, fetch: true);
                    ScissorOff(gl);
                }
                else
                    Layers.Present(gl, rt, dx, dy, end, null, (uint)rootFbo, fbW, fbH, 0, 0, rvx, rvy, rvw, rvh, fetch: true);
                _tilesShown++;
            }
        if (BdvEngine.Graphics.GpuPassTimes.Lanes)
            Lbl("dom: root");
        SetTarget(sh, fbW, fbH, 0, 0);
        _curProg = null;
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        DrawCalls++;
    }

    /// <summary>Debug (eval): the root-level ops of the last submit — the node runs and what is drawn directly between them
    /// (instances named by Painter.TraceSrc after Painter.TraceNext()).</summary>
    internal static string DescribeOps(DisplayList? dl = null, int maxNames = 6)
    {
        dl ??= _drawnList;
        if (dl == null)
            return "no list";
        var sb = new System.Text.StringBuilder();
        int depth = 0;
        foreach (var op in _fops)
        {
            switch (op.Kind)
            {
                case OpKind.Begin:
                    if (depth++ == 0)
                    {
                        ref var bi = ref dl.Items[op.Arg];
                        int le = op.Arg + (int)bi.Extra;
                        sb.Append($"layer #{op.Arg}..{le} node {dl.Node[op.Arg]} rect {bi.RX},{bi.RY} {bi.RW}x{bi.RH} end {dl.Bounds[le]} {Name(op.Arg)}\n");
                    }
                    break;
                case OpKind.End:
                    depth--;
                    break;
                case OpKind.Backdrop:
                    if (depth == 0)
                        sb.Append($"backdrop #{op.Arg} {Name(op.Arg)}\n");
                    break;
                case OpKind.Group:
                    if (depth == 0)
                    {
                        var g = _groups[op.Arg];
                        var gn = new List<string>();
                        foreach (var (_, from, to) in g.Parts)
                        for (int i = from; i < to && gn.Count < maxNames * 3; i++)
                        {
                            string nm = Name(i);
                            if (!gn.Contains(nm))
                                gn.Add(nm);
                        }
                        sb.Append($"group #{g.Start}..{g.End} at {g.X},{g.Y} {g.W}x{g.H} parts {g.Parts.Count} {string.Join(" ", gn)}\n");
                    }
                    break;
                case OpKind.NodeRun:
                    {
                        var r = _nodeRuns[op.Arg];
                        sb.Append($"RUN node {r.Node} ord {r.Ord} n {r.N} parts {r.Parts.Count} #{r.Start}..{r.End} NB {r.NB} [{string.Join(" ", r.Parts.Select(p => $"{p.from}-{p.to}"))}]\n");
                        break;
                    }
                default:
                    {
                        if (depth > 0)
                            break;
                        var bt = _batches[op.Arg];
                        int a = op.From >= 0 ? op.From : bt.Start, b = op.To >= 0 ? op.To : bt.Start + bt.Count;
                        var why = new Dictionary<string, int>();
                        var names = new List<string>();
                        for (int i = a; i < b; i++)
                        {
                            string w = dl.Node[i] == 0 ? "node0" : (dl.NFlag[i] & DisplayList.NClipped) != 0 ? (dl.Anim[i] != 0 ? "anim" : "livetex") : "?";
                            if (Volatile(dl, i))
                                w += "+volatile";
                            why[w] = why.GetValueOrDefault(w) + 1;
                            if (dl.Node[i] != 0 && names.Count < maxNames)
                            {
                                string nm = Name(i);
                                if (!names.Contains(nm))
                                    names.Add(nm);
                            }
                        }
                        var ub = default(Damage.Box);
                        for (int i = a; i < b; i++)
                            ub = ub.Union(dl.Bounds[i]);
                        sb.Append($"draw #{a}..{b} box {ub} {string.Join(", ", why.Select(kv => kv.Key + " " + kv.Value))} {string.Join(" ", names)}\n");
                        break;
                    }
            }
        }
        return sb.ToString();

        static string Name(int i) => Painter.TraceSrc != null && Painter.TraceSrc.TryGetValue(i, out var bx) ? bx.ToString() : "?";
    }

    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>Draw run <paramref name="r"/> into tile <paramref name="rt"/> (node-space rect <paramref name="tb"/>) within
    /// <paramref name="area"/> (the whole tile: cleared and drawn; else a patch under a scissor).</summary>
    private static void RasterTile(GfxContext gl, Shader sh, DisplayList dl, NodeRun r, Layers.Rt rt, in Damage.Box tb, int ox, int oy, in Damage.Box area)
    {
        Lbl("dom: scroll tile");
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, rt.Fbo);
        gl.Viewport(0, 0, (uint)TileW, (uint)TileH);
        // the instances are uploaded in device form (node space + the list's offset): the tile's origin moves with them
        SetTarget(sh, TileW, TileH, tb.X0 + ox, tb.Y0 + oy);
        gl.ClearColor(0, 0, 0, 0);
        bool whole = area.X0 <= tb.X0 && area.Y0 <= tb.Y0 && area.X1 >= tb.X1 && area.Y1 >= tb.Y1;
        if (whole)
            ScissorOff(gl);
        else
            ScissorRaw(gl, area.X0 - tb.X0, TileH - (area.Y1 - tb.Y0), area.X1 - area.X0, area.Y1 - area.Y0);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        // only the instances that reach the area (in run order: their ranges within each part)
        foreach (var (batch, from, to) in r.Parts)
        {
            int a = -1, b = -1;
            for (int i = from; i < to; i++)
                if (dl.NBounds[i].Intersects(area))
                {
                    if (a < 0)
                        a = i;
                    b = i + 1;
                }
            if (a >= 0)
                DrawBatch(gl, _batches[batch], a, b);
        }
        ScissorOff(gl);
    }

    /// <summary>Compare run <paramref name="r"/> with what <paramref name="ts"/>' tiles show: the node-space rects that changed
    /// into <see cref="_tileDirty"/>; true when everything must be drawn again.</summary>
    private static bool Validate(TileSet ts, DisplayList dl, NodeRun r)
    {
        _tileDirty.Clear();
        if (ts.Tiles.Count == 0)
            return false;
        if (ts.Glyph != GlyphAtlas.Generation || ts.Lut != GradientLut.Generation)
            return true;
        if (ts.ListVer != dl.Version)
        {
            // positions in the run (k) ↔ list indices
            int n = r.N, on = ts.N;
            int p = 0;
            // common prefix
            foreach (var (_, from, to) in r.Parts)
            {
                bool stop = false;
                for (int i = from; i < to; i++, p++)
                    if (p >= on || ts.Hash[p] != dl.Hash[i] || !SameBox(ts.NB[p], dl.NBounds[i]))
                    {
                        stop = true;
                        break;
                    }
                if (stop)
                    break;
            }
            if (p < n || p < on)
            {
                // common suffix (after the prefix)
                int s = 0;
                for (int pi = r.Parts.Count - 1; pi >= 0; pi--)
                {
                    var (_, from, to) = r.Parts[pi];
                    bool stop = false;
                    for (int i = to - 1; i >= from; i--, s++)
                    {
                        int ko = on - 1 - s, kn = n - 1 - s;
                        if (ko < p || kn < p || ts.Hash[ko] != dl.Hash[i] || !SameBox(ts.NB[ko], dl.NBounds[i]))
                        {
                            stop = true;
                            break;
                        }
                    }
                    if (stop)
                        break;
                }
                if (n == on)
                {
                    // same count: the instances that differ at the same position
                    int k = 0;
                    foreach (var (_, from, to) in r.Parts)
                        for (int i = from; i < to; i++, k++)
                            if (k >= p && k < n - s && (ts.Hash[k] != dl.Hash[i] || !SameBox(ts.NB[k], dl.NBounds[i])))
                            {
                                AddDirty(ts.NB[k]);
                                AddDirty(dl.NBounds[i]);
                            }
                }
                else
                {
                    // the middles differ: all of both
                    for (int k = p; k < on - s; k++)
                        AddDirty(ts.NB[k]);
                    int k2 = 0;
                    foreach (var (_, from, to) in r.Parts)
                        for (int i = from; i < to; i++, k2++)
                            if (k2 >= p && k2 < n - s)
                                AddDirty(dl.NBounds[i]);
                }
            }
        }
        // textures whose pixels changed since they were drawn (or that have no upload stamps)
        foreach (int k in ts.Textured)
        {
            if (k >= r.N)
                continue;
            int i = IndexInRun(r, k);
            if (i < 0)
                continue;
            var t = dl.Tex[i];
            long st = t != null ? TextureCache.StampOf(t) : -2;
            if (st < 0 || st != ts.Stamp[k])
                AddDirty(dl.NBounds[i]);
        }
        if (_tileDirty.Count > 256)
        {
            var u = default(Damage.Box);
            foreach (var d in _tileDirty)
                u = u.Union(d);
            _tileDirty.Clear();
            _tileDirty.Add(u);
        }
        return false;

        static void AddDirty(in Damage.Box b)
        {
            if (!b.Empty)
                _tileDirty.Add(b);
        }
    }

    private static bool SameBox(in Damage.Box a, in Damage.Box b) => a.X0 == b.X0 && a.Y0 == b.Y0 && a.X1 == b.X1 && a.Y1 == b.Y1;

    private static int IndexInRun(NodeRun r, int k)
    {
        foreach (var (_, from, to) in r.Parts)
        {
            if (k < to - from)
                return from + k;
            k -= to - from;
        }
        return -1;
    }

    /// <summary>Remember what the tiles of <paramref name="ts"/> show now: run <paramref name="r"/> of <paramref name="dl"/>.</summary>
    private static void SnapshotRun(TileSet ts, DisplayList dl, NodeRun r)
    {
        ts.Glyph = GlyphAtlas.Generation;
        ts.Lut = GradientLut.Generation;
        if (ts.ListVer == dl.Version && ts.N == r.N)
        {
            // the same list: only the texture stamps move on
            foreach (int q in ts.Textured)
            {
                int i = IndexInRun(r, q);
                if (i >= 0 && dl.Tex[i] is { } t)
                    ts.Stamp[q] = TextureCache.StampOf(t);
            }
            return;
        }
        ts.ListVer = dl.Version;
        int n = r.N;
        if (ts.Hash.Length < n)
        {
            int cap = Math.Max(n, ts.Hash.Length * 2);
            ts.Hash = new ulong[cap];
            ts.NB = new Damage.Box[cap];
            ts.Stamp = new long[cap];
        }
        ts.N = n;
        ts.Textured.Clear();
        int k = 0;
        foreach (var (_, from, to) in r.Parts)
        {
            Array.Copy(dl.Hash, from, ts.Hash, k, to - from);
            Array.Copy(dl.NBounds, from, ts.NB, k, to - from);
            for (int i = from; i < to; i++, k++)
                if (dl.Tex[i] is { } t)
                {
                    ts.Stamp[k] = TextureCache.StampOf(t);
                    ts.Textured.Add(k);
                }
        }
    }

    private static void DropDirty(TileSet ts)
    {
        _tileScratch.Clear();
        foreach (var (t, _) in ts.Tiles)
        {
            var tb = new Damage.Box(t.tx * TileW, t.ty * TileH, (t.tx + 1) * TileW, (t.ty + 1) * TileH);
            foreach (var d in _tileDirty)
            if (d.Intersects(tb))
            {
                _tileScratch.Add(t);
                break;
            }
        }
        foreach (var t in _tileScratch)
        {
            Layers.Release(ts.Tiles[t]);
            ts.Tiles.Remove(t);
        }
    }

    private static void DropTiles(TileSet ts)
    {
        foreach (var rt in ts.Tiles.Values)
            Layers.Release(rt);
        ts.Tiles.Clear();
    }

    /// <summary>Give back the tiles of <paramref name="ts"/> outside <paramref name="keep"/> (node space).</summary>
    private static void TrimTiles(TileSet ts, in Damage.Box keep)
    {
        _tileScratch.Clear();
        foreach (var (t, _) in ts.Tiles)
        {
            var tb = new Damage.Box(t.tx * TileW, t.ty * TileH, (t.tx + 1) * TileW, (t.ty + 1) * TileH);
            if (!tb.Intersects(keep))
                _tileScratch.Add(t);
        }
        foreach (var t in _tileScratch)
        {
            Layers.Release(ts.Tiles[t]);
            ts.Tiles.Remove(t);
        }
    }

    /// <summary>End of a submit: tile sets not drawn for a while are given back.</summary>
    private static void EndTileFrame()
    {
        if (_tileSets.Count == 0)
            return;
        _tileSetsGone.Clear();
        foreach (var (k, ts) in _tileSets)
        if (_cacheFrame - ts.Seen > 30)
        {
            DropTiles(ts);
            _tileSetsGone.Add(k);
        }
        foreach (var k in _tileSetsGone)
            _tileSets.Remove(k);
    }
}
