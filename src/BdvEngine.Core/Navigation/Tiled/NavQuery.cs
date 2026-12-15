// [wyrdmark-nav] Path queries over the resident tiles — thread-safe (one scratch per thread, tiles are immutable), allocation-free
// once warm. Fine A* over rectangles and their portals (crossings into neighbour tiles resolved by matching the tiles' border
// edges), off-mesh links (auto jumps / drops, game doors / ladders); hierarchical for long paths: A* over (tile, component) nodes
// first, then the fine search restricted to the tiles of that coarse corridor; string pulling (simple stupid funnel) per
// walkable run, split at links.
using System.Numerics;

namespace BdvEngine.Navigation;

internal sealed class NavQuery
{
    [ThreadStatic] private static NavQuery? t_q;
    public static NavQuery Get(NavWorld w)
    {
        var q = t_q ??= new NavQuery();
        q.W = w;
        return q;
    }
    private NavWorld W = null!;
    private static readonly int[] Dx = { -1, 0, 1, 0 }, Dz = { 0, 1, 0, -1 };

    // ── fine search nodes ──
    private int _cap;
    private ulong[] _ref = Array.Empty<ulong>();
    private int[] _parent = Array.Empty<int>();
    private float[] _g = Array.Empty<float>(), _f = Array.Empty<float>();
    private Vector3[] _pos = Array.Empty<Vector3>(), _pa = Array.Empty<Vector3>(), _pb = Array.Empty<Vector3>();
    private byte[] _via = Array.Empty<byte>();      // 0 walked (portal _pa→_pb), 1 auto link, 2 game link, 255 start
    private int[] _viaId = Array.Empty<int>();
    private Vector3[] _linkStart = Array.Empty<Vector3>();
    private byte[] _linkType = Array.Empty<byte>();
    private byte[] _closed = Array.Empty<byte>();
    private int _count;
    private int[] _table = Array.Empty<int>(); private int[] _tableStamp = Array.Empty<int>(); private int _stamp;
    private int[] _heap = Array.Empty<int>(); private int _heapN;

    // ── coarse search nodes (tile, component) ──
    private readonly Dictionary<ulong, int> _cIndex = new(2048);
    private readonly List<ulong> _cKey = new(2048);
    private readonly List<int> _cParent = new(2048);
    private readonly List<float> _cG = new(2048);
    private readonly List<Vector3> _cPos = new(2048);
    private readonly PriorityQueue<int, float> _cOpen = new(2048);
    private readonly HashSet<ulong> _cSeen = new(2048);
    private readonly HashSet<long> _allowed = new(1024);
    private bool _restrict;

    // ── funnel scratch ──
    private readonly List<int> _chain = new(512);
    private readonly List<Vector3> _lefts = new(512), _rights = new(512), _run = new(512);

    private void Ensure(int n)
    {
        if (_cap >= n)
            return;
        _cap = n;
        _ref = new ulong[n];
        _parent = new int[n];
        _g = new float[n];
        _f = new float[n];
        _pos = new Vector3[n];
        _pa = new Vector3[n];
        _pb = new Vector3[n];
        _via = new byte[n];
        _viaId = new int[n];
        _linkStart = new Vector3[n];
        _linkType = new byte[n];
        _closed = new byte[n];
        _heap = new int[n];
        int t = 1;
        while (t < n * 2)
            t <<= 1;
        _table = new int[t];
        _tableStamp = new int[t];
    }

    /// <summary>Allocate this thread's search scratch now (a thread's first query otherwise does it).</summary>
    public void Warm() => Ensure(W.Settings.MaxSearchNodes);

    private static int Hash(ulong r)
    {
        ulong h = r * 0x9E3779B97F4A7C15UL;
        return (int)(h >> 33);
    }
    private int Lookup(ulong r)
    {
        int mask = _table.Length - 1;
        for (int i = Hash(r) & mask; ; i = (i + 1) & mask)
        {
            if (_tableStamp[i] != _stamp)
                return -1;
            int n = _table[i];
            if (_ref[n] == r)
                return n;
        }
    }
    private int Insert(ulong r)
    {
        if (_count >= _cap)
            return -1;
        int mask = _table.Length - 1;
        for (int i = Hash(r) & mask; ; i = (i + 1) & mask)
        {
            if (_tableStamp[i] != _stamp)
            {
                int n = _count++;
                _tableStamp[i] = _stamp;
                _table[i] = n;
                _ref[n] = r;
                _closed[n] = 0;
                return n;
            }
            if (_ref[_table[i]] == r)
                return _table[i];
        }
    }

    private void Push(int n)
    {
        int i = _heapN++;
        while (i > 0)
        {
            int p = (i - 1) >> 1;
            if (_f[_heap[p]] <= _f[n])
                break;
            _heap[i] = _heap[p];
            i = p;
        }
        _heap[i] = n;
    }
    private int Pop()
    {
        int top = _heap[0];
        int last = _heap[--_heapN];
        int i = 0;
        while (true)
        {
            int l = i * 2 + 1;
            if (l >= _heapN)
                break;
            int r = l + 1, m = r < _heapN && _f[_heap[r]] < _f[_heap[l]] ? r : l;
            if (_f[_heap[m]] >= _f[last])
                break;
            _heap[i] = _heap[m];
            i = m;
        }
        if (_heapN > 0)
            _heap[i] = last;
        return top;
    }

    // ═════════════════════════════ nearest ═════════════════════════════

    public bool Nearest(int type, Vector3 p, float radius, float maxDy, out NavPolyRef poly, out Vector3 point)
    {
        poly = default;
        point = p;
        float ts = W.Settings.TileSize;
        int tx = (int)MathF.Floor(p.X / ts), tz = (int)MathF.Floor(p.Z / ts);
        float bestD = float.MaxValue;
        for (int dz = -1; dz <= 1; dz++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx != 0 || dz != 0)
                {
                    // only neighbours the radius reaches into
                    float ex = dx < 0 ? p.X - tx * ts : dx > 0 ? (tx + 1) * ts - p.X : 0;
                    float ez = dz < 0 ? p.Z - tz * ts : dz > 0 ? (tz + 1) * ts - p.Z : 0;
                    if (ex > radius || ez > radius)
                        continue;
                }
                if (!W.TryGetTile(type, tx + dx, tz + dz, out var tile))
                    continue;
                int q = tile.Nearest(p, radius, maxDy, out var pt);
                if (q < 0)
                    continue;
                float d = (pt.X - p.X) * (pt.X - p.X) + (pt.Z - p.Z) * (pt.Z - p.Z) + 0.01f * (pt.Y - p.Y) * (pt.Y - p.Y);
                if (d < bestD)
                {
                    bestD = d;
                    poly = tile.Ref(q);
                    point = pt;
                }
                if (dx == 0 && dz == 0 && d < 1e-6f)
                    return true;
            }
        return poly.IsValid;
    }

    // ═════════════════════════════ path ═════════════════════════════

    public bool FindPath(int type, Vector3 start, Vector3 end, NavPathResult path, in NavQueryOptions opt)
    {
        path.Clear();
        var t = W.Types[type];
        float snap = opt.SnapRadius > 0 ? opt.SnapRadius : MathF.Max(2f, t.Radius * 3);
        float snapDy = MathF.Max(t.Height, 3f);
        if (!Nearest(type, start, snap, snapDy, out var s, out var sp))
        {
            path.Status = NavPathStatus.Failed;
            return false;
        }
        bool haveGoal = Nearest(type, end, snap, snapDy, out var g, out var gp);
        if (!haveGoal)
            gp = end;
        float ts = W.Settings.TileSize;
        int far = Math.Max(Math.Abs(s.TileX - (int)MathF.Floor(gp.X / ts)), Math.Abs(s.TileZ - (int)MathF.Floor(gp.Z / ts)));
        bool hier = opt.Hierarchical ?? far >= W.Settings.HierarchicalTiles;
        _restrict = false;
        if (hier)
        {
            path.Hierarchical = true;
            bool reached = Coarse(type, s, haveGoal ? g : default, gp, out int coarseExpanded, out ulong bestCoarse, opt.LinkFlags);
            path.CoarseExpanded = coarseExpanded;
            // the fine search runs inside the coarse corridor's tiles (+ their 4-neighbours for straighter paths)
            _allowed.Clear();
            if (_cIndex.TryGetValue(reached ? CoarseGoalKey : bestCoarse, out int tail))
            {
                for (int n = tail; n >= 0; n = _cParent[n])
                {
                    int cx = (short)(_cKey[n] >> 48), cz = (short)(_cKey[n] >> 32);
                    _allowed.Add(NavWorld.Key(cx, cz));
                    for (int d = 0; d < 4; d++)
                        _allowed.Add(NavWorld.Key(cx + Dx[d], cz + Dz[d]));
                }
                _restrict = true;
            }
            if (!reached)
                haveGoal = false;   // unreachable: partial towards it, inside what is reachable
        }
        bool ok = Fine(type, t, s, sp, haveGoal ? g : default, gp, opt, path, out int last);
        _restrict = false;
        if (last < 0)
        {
            path.Status = NavPathStatus.Failed;
            return false;
        }
        BuildPoints(last, sp, ok ? gp : NearestIn(type, last, gp), path);
        path.Status = ok ? NavPathStatus.Complete : NavPathStatus.Partial;
        return true;
    }

    private ulong CoarseGoalKey;

    /// <summary>The point of node <paramref name="n"/>'s polygon nearest <paramref name="p"/> (a partial path's end).</summary>
    private Vector3 NearestIn(int type, int n, Vector3 p)
    {
        var r = new NavPolyRef(_ref[n]);
        if (!W.TryGetTile(type, r.TileKey, out var tile) || tile.Stamp != r.Stamp)
            return _pos[n];
        tile.PolyRect(r.Poly, out float x0, out float z0, out float x1, out float z1);
        float m = tile.Cell * 0.01f;
        float x = Math.Clamp(p.X, x0 + m, x1 - m), z = Math.Clamp(p.Z, z0 + m, z1 - m);
        return new Vector3(x, tile.FloorY(r.Poly, x, z), z);
    }

    private float AreaCost(NavAgentType t, byte area, in NavQueryOptions opt)
    {
        if ((opt.ExcludeAreas & (1UL << area)) != 0)
            return float.PositiveInfinity;
        return t.AreaCost[area];
    }

    /// <summary>The fine A*: returns true when the goal polygon was reached; <paramref name="last"/> = the goal node, or the node
    /// nearest the goal (partial), or −1.</summary>
    private bool Fine(int type, NavAgentType t, NavPolyRef s, Vector3 sp, NavPolyRef g, Vector3 gp, in NavQueryOptions opt, NavPathResult path, out int last)
    {
        int budget = opt.MaxNodes > 0 ? opt.MaxNodes : W.Settings.MaxSearchNodes;
        Ensure(budget);
        _stamp++;
        _count = 0;
        _heapN = 0;
        float hScale = t.MinCost() * 0.999f;
        int n0 = Insert(s.Raw);
        _parent[n0] = -1;
        _g[n0] = 0;
        _pos[n0] = sp;
        _via[n0] = 255;
        _f[n0] = Vector3.Distance(sp, gp) * hScale;
        Push(n0);
        int best = n0;
        float bestH = _f[n0];
        float climb = t.MaxClimb + 0.15f;
        int expanded = 0;
        while (_heapN > 0)
        {
            int cur = Pop();
            if (_closed[cur] != 0)
                continue;
            _closed[cur] = 1;
            expanded++;
            var cref = new NavPolyRef(_ref[cur]);
            if (g.IsValid && cref.Raw == g.Raw)
            {
                path.Expanded = expanded;
                last = cur;
                return true;
            }
            float h = _f[cur] - _g[cur];
            if (h < bestH)
            {
                bestH = h;
                best = cur;
            }
            if (!W.TryGetTile(type, cref.TileKey, out var tile) || tile.Stamp != cref.Stamp)
                continue;
            int p = cref.Poly;
            ref readonly var poly = ref tile.Polys[p];
            float cost = AreaCost(t, poly.Area, opt);
            var from = _pos[cur];
            // edges: portals and crossings
            for (int e = poly.FirstEdge, end = e + poly.EdgeCount; e < end; e++)
            {
                ref readonly var ed = ref tile.Edges[e];
                if (ed.Neighbor == -2)
                    continue;
                if (ed.Neighbor >= 0)
                {
                    ref readonly var q = ref tile.Polys[ed.Neighbor];
                    if (float.IsPositiveInfinity(AreaCost(t, q.Area, opt)))
                        continue;
                    tile.EdgeEnds(p, e, out var a, out var b);
                    Relax(cur, tile.Ref(ed.Neighbor).Raw, (a + b) * 0.5f, a, b, cost, from, gp, hScale, 0, 0, default, 0);
                }
                else
                {
                    int side = ed.Side, os = (side + 2) & 3;
                    if (!W.TryGetTile(type, tile.Tx + Dx[side], tile.Tz + Dz[side], out var nt))
                        continue;
                    if (_restrict && !_allowed.Contains(nt.Key))
                        continue;
                    var list = nt.Border[os];
                    for (int i = LowerBound(nt, list, ed.From); i < list.Length; i++)
                    {
                        ref readonly var oe = ref nt.Edges[list[i]];
                        if (oe.From >= ed.To)
                            break;
                        int lo = Math.Max(ed.From, oe.From), hi = Math.Min(ed.To, oe.To);
                        if (hi <= lo)
                            continue;
                        float ya = EdgeY(ed, (lo + hi) * 0.5f), yb = EdgeY(oe, (lo + hi) * 0.5f);
                        if (MathF.Abs(ya - yb) > climb)
                            continue;
                        int q = OwnerOf(nt, list[i]);
                        if (float.IsPositiveInfinity(AreaCost(t, nt.Polys[q].Area, opt)))
                            continue;
                        Crossing(tile, p, side, lo, hi, ya, yb, out var a, out var b);
                        Relax(cur, nt.Ref(q).Raw, (a + b) * 0.5f, a, b, cost, from, gp, hScale, 0, 0, default, 0);
                    }
                }
            }
            // auto links
            for (int li = poly.FirstLink, lend = li + poly.LinkCount; li < lend; li++)
            {
                ref readonly var l = ref tile.Links[li];
                NavPolyRef to;
                if (l.ToPoly >= 0)
                    to = tile.Ref(l.ToPoly);
                else if (!ResolveAt(type, l.End, 0.6f, out to))
                    continue;
                if (_restrict && !_allowed.Contains(to.TileKey))
                    continue;
                if (!PolyPassable(type, t, to, opt))
                    continue;
                float lc = Vector3.Distance(from, l.Start) * cost + l.Cost;
                RelaxLink(cur, to.Raw, l.End, l.Start, lc, gp, hScale, 1, li, l.Type);
            }
            // game links (doors, ladders) starting in this tile
            if (W.LinksByTile.TryGetValue(tile.Key, out var gl))
                foreach (var L in gl)
                {
                    if (!L.Enabled || (L.D.Flags & ~(opt.LinkFlags ?? t.LinkFlags)) != 0 || (L.D.TypeMask != 0 && (L.D.TypeMask & (1UL << type)) == 0))
                        continue;
                    for (int dir = 0; dir < 2; dir++)
                    {
                        if (dir == 1 && !L.D.Bidirectional)
                            break;
                        var a = dir == 0 ? L.D.Start : L.D.End;
                        var b = dir == 0 ? L.D.End : L.D.Start;
                        if (!ResolveAt(type, a, L.D.SnapRadius, out var ar) || ar.Raw != cref.Raw)
                            continue;
                        if (!ResolveAt(type, b, L.D.SnapRadius, out var br))
                            continue;
                        if (_restrict && !_allowed.Contains(br.TileKey))
                            continue;
                        if (!PolyPassable(type, t, br, opt))
                            continue;
                        float lc = Vector3.Distance(from, a) * cost + Vector3.Distance(a, b) * MathF.Max(0.01f, L.D.CostMultiplier);
                        RelaxLink(cur, br.Raw, b, a, lc, gp, hScale, 2, L.Id, L.D.Type);
                    }
                }
        }
        path.Expanded = expanded;
        last = best;
        return false;
    }

    private bool PolyPassable(int type, NavAgentType t, NavPolyRef r, in NavQueryOptions opt)
    {
        if (!W.TryGetTile(type, r.TileKey, out var tile) || tile.Stamp != r.Stamp)
            return false;
        return !float.IsPositiveInfinity(AreaCost(t, tile.Polys[r.Poly].Area, opt));
    }

    private bool ResolveAt(int type, Vector3 p, float radius, out NavPolyRef r)
    {
        r = default;
        if (!W.TryGetTileAt(type, p.X, p.Z, out var tile))
            return false;
        int q = tile.PolyAt(p.X, p.Y, p.Z, 0.75f, out _);
        if (q < 0)
            q = tile.Nearest(p, radius, 1.5f, out _);
        if (q < 0)
            return false;
        r = tile.Ref(q);
        return true;
    }

    private void Relax(int cur, ulong next, Vector3 pos, Vector3 pa, Vector3 pb, float cost, Vector3 from, Vector3 gp, float hScale, byte via, int viaId, Vector3 linkStart, byte linkType)
    {
        float gNew = _g[cur] + Vector3.Distance(from, pos) * cost;
        int n = Lookup(next);
        if (n >= 0)
        {
            if (_closed[n] != 0 || gNew >= _g[n])
                return;
        }
        else
        {
            n = Insert(next);
            if (n < 0)
                return;
        }
        _parent[n] = cur;
        _g[n] = gNew;
        _pos[n] = pos;
        _pa[n] = pa;
        _pb[n] = pb;
        _via[n] = via;
        _viaId[n] = viaId;
        _linkStart[n] = linkStart;
        _linkType[n] = linkType;
        _f[n] = gNew + Vector3.Distance(pos, gp) * hScale;
        _closed[n] = 0;
        Push(n);
    }

    private void RelaxLink(int cur, ulong next, Vector3 end, Vector3 start, float addCost, Vector3 gp, float hScale, byte via, int id, NavLinkType type)
    {
        float gNew = _g[cur] + addCost;
        int n = Lookup(next);
        if (n >= 0)
        {
            if (_closed[n] != 0 || gNew >= _g[n])
                return;
        }
        else
        {
            n = Insert(next);
            if (n < 0)
                return;
        }
        _parent[n] = cur;
        _g[n] = gNew;
        _pos[n] = end;
        _pa[n] = start;
        _pb[n] = end;
        _via[n] = via;
        _viaId[n] = id;
        _linkStart[n] = start;
        _linkType[n] = (byte)type;
        _f[n] = gNew + Vector3.Distance(end, gp) * hScale;
        _closed[n] = 0;
        Push(n);
    }

    /// <summary>Where to start scanning a side's border edges (sorted by From) for overlaps with [from, …): edges of different
    /// levels (a bridge over the ground) may overlap each other, so To is not monotonic — scan from the first edge that can
    /// overlap. Sides hold a handful of edges; the scan stops at the first edge starting past the range.</summary>
    private static int LowerBound(NavTile nt, int[] list, int from)
    {
        int lo = 0, hi = list.Length;
        int reach = nt.N;   // no edge is longer than the tile side
        while (lo < hi)
        {
            int m = (lo + hi) >> 1;
            if (nt.Edges[list[m]].From + reach <= from)
                lo = m + 1;
            else
                hi = m;
        }
        return lo;
    }

    private static float EdgeY(in NavTileEdge e, float along)
    {
        float len = e.To - e.From - 1;
        if (len <= 0)
            return e.YFrom;
        float u = Math.Clamp((along - 0.5f - e.From) / len, 0, 1);
        return e.YFrom + (e.YTo - e.YFrom) * u;
    }

    /// <summary>World ends of the overlap [lo, hi) of a crossing on side <paramref name="side"/> of polygon p.</summary>
    private static void Crossing(NavTile tile, int p, int side, int lo, int hi, float ya, float yb, out Vector3 a, out Vector3 b)
    {
        ref readonly var poly = ref tile.Polys[p];
        float y = (ya + yb) * 0.5f, c = tile.Cell;
        switch (side)
        {
            case 0:
                {
                    float x = tile.OriginX + poly.X0 * c;
                    a = new(x, y, tile.OriginZ + lo * c);
                    b = new(x, y, tile.OriginZ + hi * c);
                    break;
                }
            case 2:
                {
                    float x = tile.OriginX + (poly.X1 + 1) * c;
                    a = new(x, y, tile.OriginZ + lo * c);
                    b = new(x, y, tile.OriginZ + hi * c);
                    break;
                }
            case 1:
                {
                    float z = tile.OriginZ + (poly.Z1 + 1) * c;
                    a = new(tile.OriginX + lo * c, y, z);
                    b = new(tile.OriginX + hi * c, y, z);
                    break;
                }
            default:
                {
                    float z = tile.OriginZ + poly.Z0 * c;
                    a = new(tile.OriginX + lo * c, y, z);
                    b = new(tile.OriginX + hi * c, y, z);
                    break;
                }
        }
    }

    /// <summary>The polygon owning edge <paramref name="e"/> (edges are stored per polygon, in polygon order).</summary>
    private static int OwnerOf(NavTile t, int e) => t.Edges[e].Owner;

    // ═════════════════════════════ points (funnel) ═════════════════════════════

    private void BuildPoints(int last, Vector3 sp, Vector3 gp, NavPathResult path)
    {
        _chain.Clear();
        for (int n = last; n >= 0; n = _parent[n])
            _chain.Add(n);
        _chain.Reverse();
        foreach (int n in _chain)
            path.Corridor.Add(new NavPolyRef(_ref[n]));
        // split into walkable runs at links; funnel each run through its portals
        var runStart = sp;
        _lefts.Clear();
        _rights.Clear();
        _lefts.Add(sp);
        _rights.Add(sp);
        for (int i = 1; i < _chain.Count; i++)
        {
            int n = _chain[i];
            if (_via[n] == 0)
            {
                var a = _pa[n];
                var b = _pb[n];
                // orient: travel direction = from the previous entry point to this portal's middle
                var prev = _pos[_chain[i - 1]];
                var mid = (a + b) * 0.5f;
                var dir = mid - prev;
                if (dir.X * dir.X + dir.Z * dir.Z < 1e-8f)
                    dir = mid - runStart;
                bool aLeft = dir.Z * (a.X - mid.X) - dir.X * (a.Z - mid.Z) > 0;   // the funnel loop's convention (NavMesh.FunnelRun)
                _lefts.Add(aLeft ? a : b);
                _rights.Add(aLeft ? b : a);
                continue;
            }
            // a link: close the run at its start, emit the link, open a new run at its end
            var ls = _linkStart[n];
            _lefts.Add(ls);
            _rights.Add(ls);
            Funnel(path, linkAtEnd: n);
            _lefts.Clear();
            _rights.Clear();
            runStart = _pos[n];
            _lefts.Add(runStart);
            _rights.Add(runStart);
        }
        _lefts.Add(gp);
        _rights.Add(gp);
        Funnel(path, linkAtEnd: -1);
    }

    /// <summary>Simple stupid funnel over _lefts/_rights (first = apex, last = goal); appends corners; the last point of a run that
    /// ends at a link is tagged with it, and the link's far end opens the next run.</summary>
    private void Funnel(NavPathResult path, int linkAtEnd)
    {
        _run.Clear();
        var apex = _lefts[0];
        int apexIndex = 0, leftIndex = 0, rightIndex = 0;
        var pl = _lefts[0];
        var pr = _rights[0];
        _run.Add(apex);
        for (int i = 1; i < _lefts.Count; i++)
        {
            var left = _lefts[i];
            var right = _rights[i];
            if (Cross2(apex, pr, right) <= 0f)
            {
                if (Same(apex, pr) || Cross2(apex, pl, right) > 0f)
                {
                    pr = right;
                    rightIndex = i;
                }
                else
                {
                    Add(_run, pl);
                    apex = pl;
                    apexIndex = leftIndex;
                    pl = apex;
                    pr = apex;
                    leftIndex = apexIndex;
                    rightIndex = apexIndex;
                    i = apexIndex;
                    continue;
                }
            }
            if (Cross2(apex, pl, left) >= 0f)
            {
                if (Same(apex, pl) || Cross2(apex, pr, left) < 0f)
                {
                    pl = left;
                    leftIndex = i;
                }
                else
                {
                    Add(_run, pr);
                    apex = pr;
                    apexIndex = rightIndex;
                    pl = apex;
                    pr = apex;
                    leftIndex = apexIndex;
                    rightIndex = apexIndex;
                    i = apexIndex;
                    continue;
                }
            }
        }
        Add(_run, _lefts[^1]);
        for (int i = 0; i < _run.Count; i++)
        {
            if (path.Points.Count > 0 && Vector3.DistanceSquared(path.Points[^1].Position, _run[i]) < 1e-6f)
            {
                if (i == _run.Count - 1 && linkAtEnd >= 0)
                    path.Points[^1] = LinkPoint(path.Points[^1].Position, linkAtEnd);
                continue;
            }
            bool lastOfRun = i == _run.Count - 1;
            path.Points.Add(lastOfRun && linkAtEnd >= 0 ? LinkPoint(_run[i], linkAtEnd) : new NavPathPoint(_run[i]));
        }
    }

    private NavPathPoint LinkPoint(Vector3 p, int node) => new(p, _viaId[node], (NavLinkType)_linkType[node], _via[node] == 2);
    private static bool Same(Vector3 a, Vector3 b) => (a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z) < 1e-8f;
    private static void Add(List<Vector3> l, Vector3 p)
    {
        if (l.Count > 0 && Vector3.DistanceSquared(l[^1], p) < 1e-6f)
            return;
        l.Add(p);
    }
    private static float Cross2(Vector3 a, Vector3 b, Vector3 c) => (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);

    // ═════════════════════════════ coarse (hierarchical) ═════════════════════════════

    private static ulong CKeyXZ(int x, int z, int comp) => ((ulong)(ushort)x << 48) | ((ulong)(ushort)z << 32) | ((ulong)(uint)comp & 0xFFFF);

    /// <summary>A* over (tile, component) nodes. True when the goal's component was reached; the corridor is in _cParent.</summary>
    private bool Coarse(int type, NavPolyRef s, NavPolyRef g, Vector3 gp, out int expanded, out ulong bestKey, NavLinkFlags? linkFlags = null)
    {
        _cIndex.Clear();
        _cKey.Clear();
        _cParent.Clear();
        _cG.Clear();
        _cPos.Clear();
        _cOpen.Clear();
        _cSeen.Clear();
        expanded = 0;
        var t = W.Types[type];
        float hScale = t.MinCost() * 0.999f;
        if (!W.TryGetTile(type, s.TileKey, out var st))
        {
            bestKey = 0;
            return false;
        }
        ulong k0 = CKeyXZ(s.TileX, s.TileZ, st.Polys[s.Poly].Comp);
        ulong goal = 0;
        if (g.IsValid && W.TryGetTile(type, g.TileKey, out var gt))
            goal = CKeyXZ(g.TileX, g.TileZ, gt.Polys[g.Poly].Comp);
        CoarseGoalKey = goal;
        _cIndex[k0] = 0;
        _cKey.Add(k0);
        _cParent.Add(-1);
        _cG.Add(0);
        _cPos.Add(st.Comps[st.Polys[s.Poly].Comp].Center);
        _cOpen.Enqueue(0, Vector3.Distance(_cPos[0], gp));
        bestKey = k0;
        float bestH = float.MaxValue;
        float climb = t.MaxClimb + 0.15f;
        while (_cOpen.TryDequeue(out int cur, out _))
        {
            ulong key = _cKey[cur];
            if (!_cSeen.Add(key))
                continue;
            expanded++;
            if (goal != 0 && key == goal)
            {
                bestKey = key;
                return true;
            }
            float h = Vector3.Distance(_cPos[cur], gp);
            if (h < bestH)
            {
                bestH = h;
                bestKey = key;
            }
            int tx = (short)(key >> 48), tz = (short)(key >> 32), comp = (int)(key & 0xFFFF);
            if (!W.TryGetTile(type, tx, tz, out var tile))
                continue;
            // across each side: border edges of this component matched against the neighbour's opposite side
            for (int side = 0; side < 4; side++)
            {
                var list = tile.Border[side];
                if (list.Length == 0)
                    continue;
                if (!W.TryGetTile(type, tx + Dx[side], tz + Dz[side], out var nt))
                    continue;
                var other = nt.Border[(side + 2) & 3];
                foreach (int e in list)
                {
                    int p = OwnerOf(tile, e);
                    if (tile.Polys[p].Comp != comp)
                        continue;
                    ref readonly var ed = ref tile.Edges[e];
                    for (int i = LowerBound(nt, other, ed.From); i < other.Length; i++)
                    {
                        ref readonly var oe = ref nt.Edges[other[i]];
                        if (oe.From >= ed.To)
                            break;
                        int lo = Math.Max(ed.From, oe.From), hi = Math.Min(ed.To, oe.To);
                        if (hi <= lo)
                            continue;
                        if (MathF.Abs(EdgeY(ed, (lo + hi) * 0.5f) - EdgeY(oe, (lo + hi) * 0.5f)) > climb)
                            continue;
                        int q = OwnerOf(nt, other[i]);
                        if (float.IsPositiveInfinity(t.AreaCost[nt.Polys[q].Area]))
                            continue;
                        CoarseRelax(cur, CKeyXZ(nt.Tx, nt.Tz, nt.Polys[q].Comp), nt.Comps[nt.Polys[q].Comp].Center, gp, hScale);
                    }
                }
            }
            // links leaving the component (auto: into another component of this tile or another tile)
            for (int li = 0; li < tile.Links.Length; li++)
            {
                ref readonly var l = ref tile.Links[li];
                if (tile.Polys[l.FromPoly].Comp != comp)
                    continue;
                NavPolyRef to;
                if (l.ToPoly >= 0)
                    to = tile.Ref(l.ToPoly);
                else if (!ResolveAt(type, l.End, 0.6f, out to))
                    continue;
                if (!W.TryGetTile(type, to.TileKey, out var tt))
                    continue;
                CoarseRelax(cur, CKeyXZ(tt.Tx, tt.Tz, tt.Polys[to.Poly].Comp), l.End, gp, hScale);
            }
            if (W.LinksByTile.TryGetValue(tile.Key, out var gl))
                foreach (var L in gl)
                {
                    if (!L.Enabled || (L.D.Flags & ~(linkFlags ?? t.LinkFlags)) != 0 || (L.D.TypeMask != 0 && (L.D.TypeMask & (1UL << type)) == 0))
                        continue;
                    for (int dir = 0; dir < 2; dir++)
                    {
                        if (dir == 1 && !L.D.Bidirectional)
                            break;
                        var a = dir == 0 ? L.D.Start : L.D.End;
                        var b = dir == 0 ? L.D.End : L.D.Start;
                        if (!ResolveAt(type, a, L.D.SnapRadius, out var ar) || ar.TileKey != tile.Key || tile.Polys[ar.Poly].Comp != comp)
                            continue;
                        if (!ResolveAt(type, b, L.D.SnapRadius, out var br) || !W.TryGetTile(type, br.TileKey, out var bt))
                            continue;
                        CoarseRelax(cur, CKeyXZ(bt.Tx, bt.Tz, bt.Polys[br.Poly].Comp), b, gp, hScale);
                    }
                }
        }
        return false;
    }

    private void CoarseRelax(int cur, ulong key, Vector3 pos, Vector3 gp, float hScale)
    {
        if (_cSeen.Contains(key))
            return;
        float gNew = _cG[cur] + Vector3.Distance(_cPos[cur], pos) * hScale;
        if (_cIndex.TryGetValue(key, out int n))
        {
            if (gNew >= _cG[n])
                return;
            _cG[n] = gNew;
            _cParent[n] = cur;
            _cPos[n] = pos;
        }
        else
        {
            n = _cKey.Count;
            _cIndex[key] = n;
            _cKey.Add(key);
            _cParent.Add(cur);
            _cG.Add(gNew);
            _cPos.Add(pos);
        }
        _cOpen.Enqueue(n, gNew + Vector3.Distance(pos, gp) * hScale);
    }

    public bool Reachable(int type, Vector3 a, Vector3 b)
    {
        var t = W.Types[type];
        if (!Nearest(type, a, 2, t.Height, out var s, out _) || !Nearest(type, b, 2, t.Height, out var g, out _))
            return false;
        if (s.TileKey == g.TileKey && W.TryGetTile(type, s.TileKey, out var tile) && tile.Polys[s.Poly].Comp == tile.Polys[g.Poly].Comp)
            return true;
        return Coarse(type, s, g, b, out _, out _);
    }

    // ═════════════════════════════ raycast on the mesh ═════════════════════════════

    public bool Raycast(int type, Vector3 from, Vector3 to, out Vector3 hit)
    {
        hit = from;
        var t = W.Types[type];
        if (!Nearest(type, from, 1f, t.Height, out var r, out var p))
            return false;
        float dx = to.X - p.X, dz = to.Z - p.Z;
        float len = MathF.Sqrt(dx * dx + dz * dz);
        if (len < 1e-5f)
        {
            hit = p;
            return true;
        }
        float climb = t.MaxClimb + 0.15f;
        for (int guard = 0; guard < 4096; guard++)
        {
            if (!W.TryGetTile(type, r.TileKey, out var tile) || tile.Stamp != r.Stamp)
                return false;
            tile.PolyRect(r.Poly, out float x0, out float z0, out float x1, out float z1);
            // exit parameter of the segment p→to from this rectangle
            float tx = dx > 0 ? (x1 - p.X) / dx : dx < 0 ? (x0 - p.X) / dx : float.MaxValue;
            float tz = dz > 0 ? (z1 - p.Z) / dz : dz < 0 ? (z0 - p.Z) / dz : float.MaxValue;
            float te = MathF.Min(tx, tz);
            if (te >= 1f)
            {
                hit = new Vector3(to.X, tile.FloorY(r.Poly, to.X, to.Z), to.Z);
                return true;
            }
            int side = tx <= tz ? (dx > 0 ? 2 : 0) : (dz > 0 ? 1 : 3);
            var e = new Vector3(p.X + dx * te, 0, p.Z + dz * te);
            float along = side == 0 || side == 2 ? (e.Z - tile.OriginZ) / tile.Cell : (e.X - tile.OriginX) / tile.Cell;
            ref readonly var poly = ref tile.Polys[r.Poly];
            int next = int.MinValue;
            float yNext = 0;
            for (int ei = poly.FirstEdge, end = ei + poly.EdgeCount; ei < end; ei++)
            {
                ref readonly var ed = ref tile.Edges[ei];
                if (ed.Side != side || along < ed.From - 1e-4f || along > ed.To + 1e-4f)
                    continue;
                next = ed.Neighbor;
                yNext = EdgeY(ed, along);
                if (next != -2)
                    break;
            }
            float y = tile.FloorY(r.Poly, e.X, e.Z);
            if (next == -2 || next == int.MinValue)
            {
                hit = new Vector3(e.X, y, e.Z);
                return false;
            }
            var step = new Vector3(e.X + Dx[side] * 1e-3f, yNext, e.Z + Dz[side] * 1e-3f);
            if (next >= 0)
                r = tile.Ref(next);
            else
            {
                if (!W.TryGetTile(type, tile.Tx + Dx[side], tile.Tz + Dz[side], out var nt))
                {
                    hit = new Vector3(e.X, y, e.Z);
                    return false;
                }
                int q = nt.PolyAt(step.X, yNext, step.Z, climb, out _);
                if (q < 0)
                {
                    hit = new Vector3(e.X, y, e.Z);
                    return false;
                }
                r = nt.Ref(q);
            }
            p = new Vector3(e.X, y, e.Z);
            dx = to.X - p.X;
            dz = to.Z - p.Z;
            float rem = MathF.Sqrt(dx * dx + dz * dz);
            if (rem < 1e-5f)
            {
                hit = p;
                return true;
            }
            // keep the original direction (avoid drifting at shared corners): nudge past the edge
            p += new Vector3(Dx[side] * 1e-3f, 0, Dz[side] * 1e-3f);
            dx = to.X - p.X;
            dz = to.Z - p.Z;
        }
        return false;
    }
}
