using System.Diagnostics;
using System.Numerics;

namespace BdvEngine;

/// <summary>How <see cref="PhysicsWorld"/> finds candidate colliders for a query.</summary>
public enum BroadphaseMode
{
    /// <summary>Static colliders indexed in a hash grid; dynamic ones tested live. The default.</summary>
    SpatialHash,
    /// <summary>Test every collider, every query — the original implementation, kept as the
    /// reference the grid is checked against and for A/B timing.</summary>
    Linear,
}

/// <summary>Counters for an overlay or a gate.</summary>
public readonly record struct PhysicsStats(
    int Registered, int Grid, int Large, int Live, int Pending,
    int Cells, float CellSize, int Syncs, double LastSyncMs);

/// <summary>
/// The registry of live <see cref="Collider"/>s and the queries over them.
///
/// <para><b>Broadphase.</b> Static colliders (level geometry) live in a <see cref="SpatialHash"/>
/// grid with cached bounds, so a ray or an overlap only looks at the handful of colliders near it —
/// a 5,000-box dungeon costs about what a 50-box room does. Colliders flagged
/// <see cref="Collider.Dynamic"/> (characters: <see cref="CharacterController"/> sets it) are kept
/// out of the grid and tested with their live bounds every query, exactly as before.</para>
///
/// <para><b>Results are identical to a linear scan</b> — same collider, same distance, same normal,
/// same overlap order (registration order). Ties between equally-near hits go to whichever collider
/// registered first, which is what the original linear scan did.</para>
///
/// <para><b>Keeping the grid honest.</b> Collider bounds come from baked transforms, so the grid
/// syncs (re-checks every static's bounds) on the first query of each frame and whenever
/// <see cref="SyncTransforms"/> is called. A static seen moving is promoted to live testing, then
/// demoted after resting <see cref="RestSyncsBeforeDemotion"/> syncs — so a door that slides open is
/// at most one frame stale on the frame it starts moving and exact after that. A collider whose
/// owner has un-baked transform changes (built but not yet <c>RebakeMatrices()</c>'d) is held
/// pending and tested live until it settles, so building a level and querying it in the same
/// frame works. Toggling <see cref="Collider.Enabled"/>, <see cref="Collider.Layer"/> or
/// <see cref="Collider.IsTrigger"/> takes effect immediately — those are read per query.</para>
///
/// <para>Static, like the engine's other managers, because a game has one physics world in the same
/// way it has one <see cref="MaterialManager"/>. <see cref="Clear"/> resets it between levels.
/// Not thread-safe: query from the main thread.</para>
/// </summary>
public static class PhysicsWorld
{
    // Ordered registry: registration order is the tie-break that keeps results identical to the
    // linear scan. Removal leaves a null tombstone (O(1)) and the list is compacted lazily.
    private static readonly List<Collider> _registry = new();
    private static int _tombstones;
    private static long _nextSeq;

    private static readonly SpatialHash _grid = new();
    private static readonly List<Collider> _gridMembers = new();
    private static readonly List<Collider> _large = new();
    private static readonly List<Collider> _live = new();
    private static readonly List<Collider> _pending = new();
    private static readonly List<Collider> _settleScratch = new();

    private static int _queryStamp;
    private static double _lastFrameTime = double.NaN;
    private static int _syncs;
    private static double _lastSyncMs;
    private static int _tunedAtCount;
    private static float _cellSize;   // 0 = auto
    private static readonly Comparison<Collider> BySeq = (a, b) => a.Seq.CompareTo(b.Seq);

    /// <summary>Grid by default; <see cref="BroadphaseMode.Linear"/> is the original scan.</summary>
    public static BroadphaseMode Broadphase = BroadphaseMode.SpatialHash;

    /// <summary>Sync every static's bounds before EVERY query (Unity's autoSyncTransforms). Exact
    /// even for statics teleported mid-frame, at O(colliders) per query — a debugging switch, not a
    /// default. Prefer <see cref="SyncTransforms"/> after you move level geometry yourself, or
    /// <see cref="Collider.Dynamic"/> on things that always move.</summary>
    public static bool AutoSyncTransforms;

    /// <summary>A static collider spanning more grid cells than this is kept in a short list
    /// tested every query instead (terrain, a giant floor slab).</summary>
    public static int MaxCellsPerCollider = 512;

    /// <summary>
    /// Re-check every static collider's bounds on the first query of each frame (default on), so
    /// level geometry that moves is noticed without being told. Costs roughly 20–50 ns per static
    /// collider per frame (about 0.1–0.3 ms at 5,000). Turn it off for very large static worlds
    /// and call <see cref="SyncTransforms"/> yourself after moving level geometry; dynamic and
    /// promoted colliders are always exact either way.
    /// </summary>
    public static bool SyncStaticsEveryFrame = true;

    /// <summary>Syncs (≈ frames) a promoted mover must stay still before it returns to the grid.</summary>
    public static int RestSyncsBeforeDemotion = 60;

    /// <summary>Grid cell edge in world units. 0 (the default) picks one from the static colliders'
    /// sizes — about twice the median collider — and re-picks when the static set doubles.</summary>
    public static float CellSize
    {
        get => _cellSize > 0 ? _cellSize : _grid.CellSize;
        set
        {
            _cellSize = MathF.Max(0f, value);
            if (_cellSize > 0f)
                Rebuild(_cellSize);
            else
                _tunedAtCount = 0;   // back to auto: re-pick at the next settle
        }
    }

    /// <summary>Every registered collider, in registration order. Read-only — use
    /// <see cref="Register(Collider)"/> / <see cref="Unregister(Collider)"/>, which colliders call
    /// from their own Load/Unload.</summary>
    public static IReadOnlyList<Collider> Colliders
    {
        get
        {
            Compact();
            return _registry;
        }
    }

    /// <summary>Number of registered colliders (cheaper than <c>Colliders.Count</c>, which compacts).</summary>
    public static int Count => _registry.Count - _tombstones;

    public static PhysicsStats Stats => new(
        Count, _gridMembers.Count, _large.Count, _live.Count, _pending.Count,
        _grid.CellCount, _grid.CellSize, _syncs, _lastSyncMs);

    // ── registration ────────────────────────────────────────────────────────

    public static void Register(Collider c)
    {
        if (c.RegistryIndex >= 0)
            return;   // idempotent: SetOwner and Load both call this
        c.RegistryIndex = _registry.Count;
        _registry.Add(c);
        c.Seq = _nextSeq++;
        c.Promoted = false;
        c.RestSyncs = 0;
        if (c.Dynamic)
            AddTo(_live, c, BroadphaseSlot.Live);
        else
            AddTo(_pending, c, BroadphaseSlot.Pending);
    }

    /// <summary>Register many at once — a generated dungeon's walls. Same as calling
    /// <see cref="Register(Collider)"/> in a loop (which is O(1) each); the grid is built on the
    /// next query, after the transforms have been baked.</summary>
    public static void Register(IEnumerable<Collider> colliders)
    {
        foreach (var c in colliders)
            Register(c);
    }

    public static void Unregister(Collider c)
    {
        if (c.RegistryIndex < 0)
            return;
        if (c.RegistryIndex < _registry.Count && ReferenceEquals(_registry[c.RegistryIndex], c))
        {
            _registry[c.RegistryIndex] = null!;
            _tombstones++;
        }
        c.RegistryIndex = -1;
        Detach(c);
        if (_tombstones > 64 && _tombstones * 2 > _registry.Count)
            Compact();
    }

    /// <summary>Unregister many at once — streaming a dungeon section out. O(1) per collider plus
    /// its grid cells.</summary>
    public static void Unregister(IEnumerable<Collider> colliders)
    {
        foreach (var c in colliders)
            Unregister(c);
    }

    /// <summary>Drop every collider — call on a level swap, or the old level's geometry keeps
    /// colliding with the new one's.</summary>
    public static void Clear()
    {
        foreach (var c in _registry)
        {
            if (c == null)
                continue;
            c.RegistryIndex = -1;
            c.Slot = BroadphaseSlot.None;
            c.SlotIndex = -1;
            c.Promoted = false;
        }
        _registry.Clear();
        _tombstones = 0;
        _gridMembers.Clear();
        _large.Clear();
        _live.Clear();
        _pending.Clear();
        _grid.Reset(_cellSize > 0 ? _cellSize : _grid.CellSize);
        _tunedAtCount = 0;
    }

    /// <summary>
    /// Collision-only boxes in one call — a dungeon's walls, merged wall runs, invisible blockers —
    /// without a scene node per box. Each box is a <see cref="BoxCollider"/> on
    /// <paramref name="owner"/> (or on a hidden owner at the origin when null), so hits report it
    /// like any other collider. Bounds are in the owner's LOCAL space; with the default owner that
    /// is world space.
    ///
    /// <para>Call <see cref="StaticColliderSet.Remove"/> to take them all out again; with a scene
    /// owner, unloading it does the same.</para>
    /// </summary>
    public static StaticColliderSet AddStaticBoxes(IEnumerable<Bounds> boxes, int layer = 1,
                                                   SimObject? owner = null)
    {
        owner ??= new SimObject(-1, "static boxes");
        var list = new List<BoxCollider>();
        foreach (var b in boxes)
        {
            var c = new BoxCollider(b.Size, b.Center) { Layer = layer };
            owner.AddComponent(c);   // SetOwner registers it
            list.Add(c);
        }
        return new StaticColliderSet(owner, list);
    }

    internal static void OnDynamicChanged(Collider c)
    {
        if (c.RegistryIndex < 0)
            return;
        Detach(c);
        c.Promoted = false;
        if (c.Dynamic)
            AddTo(_live, c, BroadphaseSlot.Live);
        else
            AddTo(_pending, c, BroadphaseSlot.Pending);
    }

    private static void AddTo(List<Collider> list, Collider c, BroadphaseSlot slot)
    {
        c.Slot = slot;
        c.SlotIndex = list.Count;
        list.Add(c);
    }

    private static void RemoveFrom(List<Collider> list, Collider c)
    {
        int i = c.SlotIndex;
        if (i < 0 || i >= list.Count || !ReferenceEquals(list[i], c))
            i = list.IndexOf(c);
        if (i >= 0)
        {
            var last = list[^1];
            list[i] = last;
            last.SlotIndex = i;
            list.RemoveAt(list.Count - 1);
        }
        c.SlotIndex = -1;
        c.Slot = BroadphaseSlot.None;
    }

    private static void Detach(Collider c)
    {
        switch (c.Slot)
        {
            case BroadphaseSlot.Grid:
                _grid.Remove(c);
                RemoveFrom(_gridMembers, c);
                break;
            case BroadphaseSlot.Large:
                RemoveFrom(_large, c);
                break;
            case BroadphaseSlot.Live:
                RemoveFrom(_live, c);
                break;
            case BroadphaseSlot.Pending:
                RemoveFrom(_pending, c);
                break;
        }
    }

    private static void Compact()
    {
        if (_tombstones == 0)
            return;
        int w = 0;
        for (int r = 0; r < _registry.Count; r++)
        {
            var c = _registry[r];
            if (c == null)
                continue;
            c.RegistryIndex = w;
            _registry[w++] = c;
        }
        _registry.RemoveRange(w, _registry.Count - w);
        _tombstones = 0;
    }

    // ── keeping the grid in step with transforms ────────────────────────────

    /// <summary>
    /// Re-check every static collider's bounds against the grid. Runs automatically on the first
    /// query of each frame; call it yourself after teleporting level geometry if you need the grid
    /// to see it within the same frame (or set <see cref="Collider.Dynamic"/> on it).
    /// </summary>
    public static void SyncTransforms() => Sync(statics: true);

    private static void Sync(bool statics)
    {
        long start = Stopwatch.GetTimestamp();
        _syncs++;
        if (statics)
            SyncStatics();
        SyncPromoted();
        SettlePending();
        _lastSyncMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private static void SyncStatics()
    {
        // Statics seen moving become live (exact every query while they animate). Backwards, so
        // the swap-removal only ever moves an already-visited element.
        for (int i = _gridMembers.Count - 1; i >= 0; i--)
            CheckStatic(_gridMembers[i]);
        for (int i = _large.Count - 1; i >= 0; i--)
            CheckStatic(_large[i]);
    }

    /// <summary>Promoted movers that have come to rest go back to the grid.</summary>
    private static void SyncPromoted()
    {
        for (int i = _live.Count - 1; i >= 0; i--)
        {
            var c = _live[i];
            if (!c.Promoted)
                continue;
            var nb = LiveBounds(c);
            if (nb != c.SyncBounds)
            {
                c.SyncBounds = nb;
                c.RestSyncs = 0;
                continue;
            }
            if (++c.RestSyncs < RestSyncsBeforeDemotion || c.Owner == null || !IsSettled(c.Owner))
                continue;
            RemoveFrom(_live, c);
            c.Promoted = false;
            InsertStatic(c, nb);
        }
    }

    private static void CheckStatic(Collider c)
    {
        if (!c.KeyChanged())
            return;
        var b = c.WorldBounds;
        if (b != c.CachedBounds)
            Promote(c, b);
        else
            c.StoreKey();   // matrix churned (e.g. a rotation) without moving the AABB
    }

    private static void Promote(Collider c, in Bounds b)
    {
        Detach(c);
        c.CachedBounds = b;
        c.SyncBounds = b;
        c.StoreKey();
        c.Promoted = true;
        c.RestSyncs = 0;
        AddTo(_live, c, BroadphaseSlot.Live);
    }

    /// <summary>Move pending colliders whose transforms are now baked into the grid.</summary>
    private static void SettlePending()
    {
        if (_pending.Count == 0)
            return;
        _settleScratch.Clear();
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            var c = _pending[i];
            if (c.Owner == null || !IsSettled(c.Owner))
                continue;
            RemoveFrom(_pending, c);
            _settleScratch.Add(c);
        }
        if (_settleScratch.Count == 0)
            return;

        foreach (var c in _settleScratch)
            c.CachedBounds = c.WorldBounds;
        int statics = _gridMembers.Count + _large.Count + _settleScratch.Count;
        if (_cellSize <= 0f && statics >= 32 && statics >= _tunedAtCount * 2)
        {
            // Enough new geometry that the cell size chosen earlier (if any) may be badly off.
            float cs = ChooseCellSize(_settleScratch);
            _tunedAtCount = statics;
            if (cs != _grid.CellSize || _grid.CellCount == 0)
                Rebuild(cs);
        }
        foreach (var c in _settleScratch)
            InsertStatic(c, c.CachedBounds);
        _settleScratch.Clear();
    }

    /// <summary>True when no node from <paramref name="o"/> up to the root has a transform change
    /// that hasn't been baked into its matrices yet — i.e. its collider bounds are trustworthy.</summary>
    private static bool IsSettled(SimObject o)
    {
        for (var n = o; n != null; n = n.Parent)
        {
            var local = n.LocalMatrix;
            if (local != n.Transform.GetMatrix())
                return false;
            var expect = n.Parent != null ? local * n.Parent.WorldMatrix : local;
            if (n.WorldMatrix != expect)
                return false;
        }
        return true;
    }

    private static void InsertStatic(Collider c, in Bounds b, bool storeKey = true)
    {
        c.CachedBounds = b;
        // A rebuild re-files existing entries under their cached bounds and must not refresh the
        // key, or a move that hasn't been synced yet would be forgotten rather than detected.
        if (storeKey)
            c.StoreKey();
        bool finite = float.IsFinite(b.Min.X) && float.IsFinite(b.Min.Y) && float.IsFinite(b.Min.Z)
                   && float.IsFinite(b.Max.X) && float.IsFinite(b.Max.Y) && float.IsFinite(b.Max.Z);
        var range = _grid.RangeOf(b);
        if (!finite || range.Count > MaxCellsPerCollider)
        {
            AddTo(_large, c, BroadphaseSlot.Large);
            return;
        }
        _grid.Insert(c, range);
        AddTo(_gridMembers, c, BroadphaseSlot.Grid);
    }

    /// <summary>A multiple of the median collider's mean edge (<see cref="CellSizeFactor"/>): big
    /// enough that a character capsule touches few cells, small enough that a cell holds a handful
    /// of colliders.</summary>
    private static float ChooseCellSize(List<Collider> incoming)
    {
        var sizes = new List<float>(Math.Min(4096, _gridMembers.Count + incoming.Count));
        int stride = Math.Max(1, (_gridMembers.Count + incoming.Count) / 4096);
        for (int i = 0; i < _gridMembers.Count; i += stride)
            Take(_gridMembers[i]);
        for (int i = 0; i < incoming.Count; i += stride)
            Take(incoming[i]);
        if (sizes.Count == 0)
            return 4f;
        sizes.Sort();
        float median = sizes[sizes.Count / 2];
        return Math.Clamp(median * CellSizeFactor, 0.25f, 64f);

        void Take(Collider c)
        {
            var s = c.CachedBounds.Size;
            float m = (s.X + s.Y + s.Z) / 3f;
            if (float.IsFinite(m) && m > 0f)
                sizes.Add(m);
        }
    }

    /// <summary>Auto cell size = this × the median collider's mean edge.</summary>
    public static float CellSizeFactor = 2f;

    private static void Rebuild(float cellSize)
    {
        var members = _gridMembers.ToArray();
        var large = _large.ToArray();
        _gridMembers.Clear();
        _large.Clear();
        _grid.Reset(cellSize);
        foreach (var c in members)
        {
            c.Slot = BroadphaseSlot.None;
            InsertStatic(c, c.CachedBounds, storeKey: false);
        }
        foreach (var c in large)
        {
            c.Slot = BroadphaseSlot.None;
            InsertStatic(c, c.CachedBounds, storeKey: false);
        }
    }

    private static void PrepareQuery()
    {
        if (AutoSyncTransforms)
        {
            SyncTransforms();
            return;
        }
        double now = Time.Total;
        if (now != _lastFrameTime)
        {
            _lastFrameTime = now;
            Sync(SyncStaticsEveryFrame);
            return;
        }
        if (_pending.Count > 0)
            SettlePending();
    }

    private static int NextStamp()
    {
        if (_queryStamp == int.MaxValue)
        {
            foreach (var c in _registry)
            if (c != null)
                c.Stamp = 0;
            _queryStamp = 0;
        }
        return ++_queryStamp;
    }

    /// <summary>Debugging aid: how many grid entries disagree with their collider's live bounds
    /// right now. Non-zero only between moving level geometry and the next sync.</summary>
    public static int CountStale()
    {
        int n = 0;
        foreach (var c in _gridMembers)
        if (c.WorldBounds != c.CachedBounds)
            n++;
        foreach (var c in _large)
        if (c.WorldBounds != c.CachedBounds)
            n++;
        return n;
    }

    /// <summary>Bounds of a live (dynamic or pending) collider, recomputed only when its owner's
    /// matrix or its shape changed since last asked. Bounds are a pure function of those, so this
    /// is exact — and it turns "test every character on every query" from a few hundred
    /// nanoseconds each (capsule bounds need three square roots) into a matrix compare.</summary>
    private static Bounds LiveBounds(Collider c)
    {
        if (c.KeyChanged())
        {
            c.CachedBounds = c.WorldBounds;
            c.StoreKey();
        }
        return c.CachedBounds;
    }

    private static bool Eligible(Collider c, int layerMask, Collider? ignore, bool includeTriggers)
        => c.Enabled
        && !ReferenceEquals(c, ignore)
        && (c.Layer & layerMask) != 0
        && (includeTriggers || !c.IsTrigger)
        && c.Owner != null;

    // ── queries ──────────────────────────────────────────────────────────────

    /// <summary>Nearest collider along a ray. The workhorse: click-to-select in world space, line
    /// of sight, ground probes, keeping a chase camera out of walls.</summary>
    public static bool Raycast(Vector3 origin, Vector3 direction, float maxDistance,
                               out RayHit hit, int layerMask = ~0, Collider? ignore = null,
                               bool includeTriggers = false)
    {
        hit = default;
        if (direction.LengthSquared() < 1e-12f)
            return false;
        direction = Vector3.Normalize(direction);

        if (Broadphase == BroadphaseMode.Linear)
            return RaycastLinear(origin, direction, maxDistance, out hit, layerMask, ignore, includeTriggers);

        PrepareQuery();
        var q = new RayQuery(origin, direction, maxDistance, layerMask, ignore, includeTriggers);

        foreach (var c in _live)
            q.Test(c, cached: false);
        foreach (var c in _pending)
            q.Test(c, cached: false);
        foreach (var c in _large)
            q.Test(c, cached: true);
        if (_gridMembers.Count > 0)
            WalkGrid(ref q);

        if (q.BestCollider == null)
            return false;
        hit = new RayHit(q.BestCollider, origin + direction * q.Best, q.BestNormal, q.Best);
        return true;
    }

    /// <summary>3D DDA (Amanatides–Woo) through the grid, stopping once the next cell starts
    /// beyond the nearest hit so far.</summary>
    private static void WalkGrid(ref RayQuery q)
    {
        var o = q.Origin;
        var d = q.Dir;
        if (!float.IsFinite(o.X + o.Y + o.Z + d.X + d.Y + d.Z))
            return;   // NaN in, nothing out
        if (!_grid.ClipRay(o, d, q.Best, out float t0, out float tExit))
            return;

        int stamp = NextStamp();
        float cs = _grid.CellSize;
        var p = o + d * t0;
        int ix = _grid.Cell(p.X), iy = _grid.Cell(p.Y), iz = _grid.Cell(p.Z);

        int sx = d.X > 0 ? 1 : d.X < 0 ? -1 : 0;
        int sy = d.Y > 0 ? 1 : d.Y < 0 ? -1 : 0;
        int sz = d.Z > 0 ? 1 : d.Z < 0 ? -1 : 0;
        float tdx = sx != 0 ? cs / MathF.Abs(d.X) : float.PositiveInfinity;
        float tdy = sy != 0 ? cs / MathF.Abs(d.Y) : float.PositiveInfinity;
        float tdz = sz != 0 ? cs / MathF.Abs(d.Z) : float.PositiveInfinity;
        float tmx = sx != 0 ? ((ix + (sx > 0 ? 1 : 0)) * cs - o.X) / d.X : float.PositiveInfinity;
        float tmy = sy != 0 ? ((iy + (sy > 0 ? 1 : 0)) * cs - o.Y) / d.Y : float.PositiveInfinity;
        float tmz = sz != 0 ? ((iz + (sz > 0 ? 1 : 0)) * cs - o.Z) / d.Z : float.PositiveInfinity;
        float eps = cs * 1e-4f + 1e-5f;

        for (int guard = 0; guard < 1_000_000; guard++)
        {
            var cell = _grid.Get(ix, iy, iz);
            if (cell != null)
            {
                for (int i = 0; i < cell.Count; i++)
                {
                    var c = cell[i];
                    if (c.Stamp == stamp)
                        continue;
                    c.Stamp = stamp;
                    q.Test(c, cached: true);
                }
            }

            float tNext = MathF.Min(tmx, MathF.Min(tmy, tmz));
            // Keep walking while the next cell could still hold something at least as near as the
            // best hit — "at least as near" so a tie with an earlier-registered collider is seen.
            if (tNext > tExit || tNext > q.Best + eps)
                break;
            if (tmx <= tmy && tmx <= tmz)
            {
                ix += sx;
                tmx += tdx;
            }
            else if (tmy <= tmz)
            {
                iy += sy;
                tmy += tdy;
            }
            else
            {
                iz += sz;
                tmz += tdz;
            }
        }
    }

    private ref struct RayQuery
    {
        public readonly Vector3 Origin, Dir;
        private readonly int _mask;
        private readonly Collider? _ignore;
        private readonly bool _triggers;
        public float Best;
        public Collider? BestCollider;
        public Vector3 BestNormal;

        public RayQuery(Vector3 o, Vector3 d, float max, int mask, Collider? ignore, bool triggers)
        {
            Origin = o;
            Dir = d;
            Best = max;
            _mask = mask;
            _ignore = ignore;
            _triggers = triggers;
            BestCollider = null;
            BestNormal = Vector3.UnitY;
        }

        public void Test(Collider c, bool cached)
        {
            if (!Eligible(c, _mask, _ignore, _triggers))
                return;
            float dist;
            Vector3 n;
            if (cached && c is BoxCollider)
            {
                // For a box the bounds test IS the exact test; cached bounds equal live ones once synced.
                if (!Physics.RayBox(Origin, Dir, Best, c.CachedBounds, out dist, out n))
                    return;
            }
            else
            {
                var b = cached ? c.CachedBounds : LiveBounds(c);
                if (!RayHitsBounds(Origin, Dir, Best, b))
                    return;
                if (!c.Raycast(Origin, Dir, Best, out dist, out n))
                    return;
            }
            // Strictly nearer wins; an exact tie goes to the earlier registration — the linear
            // scan's behaviour, since it visits colliders in that order and keeps the first.
            if (dist < Best || (dist == Best && BestCollider != null && c.Seq < BestCollider.Seq))
            {
                Best = dist;
                BestCollider = c;
                BestNormal = n;
            }
        }
    }

    private static bool RaycastLinear(Vector3 origin, Vector3 direction, float maxDistance,
                                      out RayHit hit, int layerMask, Collider? ignore, bool includeTriggers)
    {
        hit = default;
        float best = maxDistance;
        Collider? bestCollider = null;
        Vector3 bestNormal = Vector3.UnitY;

        foreach (var c in _registry)
        {
            if (c == null || !Eligible(c, layerMask, ignore, includeTriggers))
                continue;
            // Broadphase: skip the exact test unless the ray's own bounds could reach the shape.
            if (!RayHitsBounds(origin, direction, best, c.WorldBounds))
                continue;
            if (!c.Raycast(origin, direction, best, out float d, out var n))
                continue;
            if (d >= best)
                continue;
            best = d;
            bestCollider = c;
            bestNormal = n;
        }

        if (bestCollider == null)
            return false;
        hit = new RayHit(bestCollider, origin + direction * best, bestNormal, best);
        return true;
    }

    private static bool RayHitsBounds(Vector3 o, Vector3 d, float maxDist, in Bounds b)
        => Physics.RayBox(o, d, maxDist, b, out _, out _) || b.Contains(o);

    /// <summary>Every collider overlapping a sphere. Explosion radius, "what can I interact with",
    /// trigger checks.</summary>
    public static List<Collider> OverlapSphere(Vector3 center, float radius, int layerMask = ~0,
                                               Collider? ignore = null, bool includeTriggers = true)
    {
        var result = new List<Collider>();
        OverlapSphere(center, radius, result, layerMask, ignore, includeTriggers);
        return result;
    }

    /// <summary>Allocation-free <see cref="OverlapSphere(Vector3, float, int, Collider?, bool)"/>:
    /// clears <paramref name="results"/> and fills it (registration order). Returns the count.</summary>
    public static int OverlapSphere(Vector3 center, float radius, List<Collider> results,
                                    int layerMask = ~0, Collider? ignore = null, bool includeTriggers = true)
    {
        results.Clear();
        var shape = new OverlapShape(center, center, radius, sphere: true);
        Overlap(shape, results, layerMask, ignore, includeTriggers);
        return results.Count;
    }

    /// <summary>Colliders overlapping a capsule — the shape a character occupies, so this is what
    /// "who is touching the player" asks.</summary>
    public static List<Collider> OverlapCapsule(Vector3 a, Vector3 b, float radius, int layerMask = ~0,
                                                Collider? ignore = null, bool includeTriggers = true)
    {
        var result = new List<Collider>();
        OverlapCapsule(a, b, radius, result, layerMask, ignore, includeTriggers);
        return result;
    }

    /// <summary>Allocation-free <see cref="OverlapCapsule(Vector3, Vector3, float, int, Collider?, bool)"/>:
    /// clears <paramref name="results"/> and fills it (registration order). Returns the count.</summary>
    public static int OverlapCapsule(Vector3 a, Vector3 b, float radius, List<Collider> results,
                                     int layerMask = ~0, Collider? ignore = null, bool includeTriggers = true)
    {
        results.Clear();
        var shape = new OverlapShape(a, b, radius, sphere: false);
        Overlap(shape, results, layerMask, ignore, includeTriggers);
        return results.Count;
    }

    private readonly struct OverlapShape
    {
        public readonly Vector3 A, B;
        public readonly float Radius;
        public readonly bool Sphere;
        public readonly Bounds Box;

        public OverlapShape(Vector3 a, Vector3 b, float r, bool sphere)
        {
            A = a;
            B = b;
            Radius = r;
            Sphere = sphere;
            Box = sphere
                ? Bounds.FromCenterExtents(a, new Vector3(r))
                : new Bounds(Vector3.Min(a, b) - new Vector3(r), Vector3.Max(a, b) + new Vector3(r));
        }

        public bool Hits(Collider c, bool cached)
        {
            var bounds = cached ? c.CachedBounds : LiveBounds(c);
            if (!Box.Overlaps(bounds))
                return false;
            bool box = cached && c is BoxCollider;
            if (Sphere)
                return Sd(c, A, box) <= Radius;

            // Sample along the capsule axis. Exact for boxes and spheres in practice, and cheap;
            // the alternative is a full GJK, which this engine does not need yet.
            const int samples = 5;
            for (int i = 0; i < samples; i++)
            {
                var p = Vector3.Lerp(A, B, i / (float)(samples - 1));
                if (Sd(c, p, box) <= Radius)
                    return true;
            }
            return false;
        }

        private static float Sd(Collider c, Vector3 p, bool cachedBox)
            => cachedBox ? BoxCollider.BoxSignedDistance(c.CachedBounds, p) : c.SignedDistance(p);
    }

    private static void Overlap(in OverlapShape shape, List<Collider> results, int layerMask,
                                Collider? ignore, bool includeTriggers)
    {
        if (Broadphase == BroadphaseMode.Linear)
        {
            foreach (var c in _registry)
                if (c != null && Eligible(c, layerMask, ignore, includeTriggers) && shape.Hits(c, cached: false))
                    results.Add(c);
            return;
        }

        PrepareQuery();
        foreach (var c in _live)
            if (Eligible(c, layerMask, ignore, includeTriggers) && shape.Hits(c, cached: false))
                results.Add(c);
        foreach (var c in _pending)
            if (Eligible(c, layerMask, ignore, includeTriggers) && shape.Hits(c, cached: false))
                results.Add(c);
        foreach (var c in _large)
            if (Eligible(c, layerMask, ignore, includeTriggers) && shape.Hits(c, cached: true))
                results.Add(c);

        var qb = shape.Box;
        if (_gridMembers.Count > 0 && float.IsFinite(qb.Min.X + qb.Min.Y + qb.Min.Z + qb.Max.X + qb.Max.Y + qb.Max.Z))
        {
            var r = _grid.RangeOf(qb);
            if (r.Count > _gridMembers.Count)
            {
                // A query bigger than the level: walking cells would cost more than the colliders.
                foreach (var c in _gridMembers)
                    if (Eligible(c, layerMask, ignore, includeTriggers) && shape.Hits(c, cached: true))
                        results.Add(c);
            }
            else
            {
                int stamp = NextStamp();
                for (int x = r.X0; x <= r.X1; x++)
                    for (int y = r.Y0; y <= r.Y1; y++)
                        for (int z = r.Z0; z <= r.Z1; z++)
                        {
                            var cell = _grid.Get(x, y, z);
                            if (cell == null)
                                continue;
                            for (int i = 0; i < cell.Count; i++)
                            {
                                var c = cell[i];
                                if (c.Stamp == stamp)
                                    continue;
                                c.Stamp = stamp;
                                if (Eligible(c, layerMask, ignore, includeTriggers) && shape.Hits(c, cached: true))
                                    results.Add(c);
                            }
                        }
            }
        }

        // Registration order, as the linear scan returns them. Order matters beyond tidiness: the
        // character controller sums pushes in this order, and float addition isn't associative.
        if (results.Count > 1)
            results.Sort(BySeq);
    }

    /// <summary>Ground height directly under a point, from whichever collider is highest below it.
    /// Terrain and boxes both answer, so a character walks up onto a crate the same way it walks up
    /// a hill.</summary>
    public static bool GroundHeight(Vector3 from, float searchDown, out float y, out Vector3 normal,
                                    int layerMask = ~0, Collider? ignore = null)
    {
        if (Raycast(from, -Vector3.UnitY, searchDown, out var hit, layerMask, ignore))
        {
            y = hit.Point.Y;
            normal = hit.Normal;
            return true;
        }
        y = from.Y;
        normal = Vector3.UnitY;
        return false;
    }
}

/// <summary>Colliders added in bulk by <see cref="PhysicsWorld.AddStaticBoxes"/>.</summary>
public sealed class StaticColliderSet
{
    public SimObject Owner
    {
        get;
    }
    public IReadOnlyList<BoxCollider> Colliders
    {
        get;
    }
    public int Count => Colliders.Count;

    internal StaticColliderSet(SimObject owner, List<BoxCollider> colliders)
    {
        Owner = owner;
        Colliders = colliders;
    }

    /// <summary>Unregister every box in the set and detach them from the owner.</summary>
    public void Remove()
    {
        foreach (var c in Colliders)
            Owner.RemoveComponent(c);
    }
}
