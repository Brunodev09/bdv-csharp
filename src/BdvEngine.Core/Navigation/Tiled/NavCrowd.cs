// [wyrdmark-nav] Crowd steering on the streamed navmesh: path corridors (replanned in parallel on the job workers), corner
// following with mesh shortcuts, ORCA among agents with the mesh's walls as hard constraints, WYRDMARK's gait (turn at the
// creature's turn rate, move along the facing scaled by cos of the remaining turn, slow inside 0.8 m), its stuck rule (moved
// < 20 % of the expected distance for 0.8 s → sidestep ±1.2 rad decaying, hop request, blocked flag, replan), and off-mesh
// link traversal. Core only (servers steer too); deterministic; allocation-free per update once warm.
using System.Diagnostics;
using System.Numerics;

namespace BdvEngine.Navigation;

public enum NavAgentState : byte
{
    Idle, Walking, OnLink, Arrived, Failed
}

/// <summary>How a crowd agent moves. <see cref="For"/> fills it from a type and a creature's walk/run speed and turn rate.</summary>
public struct NavCrowdParams
{
    public int Type;
    /// <summary>Avoidance radius (m): the body.</summary>
    public float Radius;
    public float Height;
    /// <summary>Desired speed (m/s): WYRDMARK's <c>def.walk</c> / <c>def.run</c>, set per state with <see cref="NavCrowd.SetSpeed"/>.</summary>
    public float Speed;
    /// <summary>Turn rate (degrees/s): <c>def.turn</c> (TS default 300).</summary>
    public float TurnRate;
    /// <summary>Arrive within this of the target (m).</summary>
    public float StopDistance;
    /// <summary>Slow down inside this distance of the target (TS: 0.8 m, speed × dist / 0.8).</summary>
    public float SlowDistance;
    /// <summary>ORCA among agents.</summary>
    public bool Avoidance;
    /// <summary>The mesh's walls as hard constraints (the centre never leaves the walkable surface).</summary>
    public bool Walls;
    /// <summary>WYRDMARK's gait: turn first, move along the facing at speed × max(0, cos(want − yaw)). False: move along the solved
    /// velocity directly (players' pets, scripted movers).</summary>
    public bool TurnThenMove;
    /// <summary>False: others take the full correction (a player, a boss, a scripted mover).</summary>
    public bool Reciprocal;
    /// <summary>False: never steered (a player the crowd only avoids; feed its position every tick).</summary>
    public bool Steer;
    /// <summary>Link permissions instead of the type's (a villager of a monster's size opens doors).</summary>
    public NavLinkFlags? LinkFlags;

    public static NavCrowdParams For(NavAgentType t, float speed, float turnDegrees = 300f, float radius = 0, float height = 0) => new()
    {
        Type = t.Index,
        Radius = radius > 0 ? radius : t.Radius,
        Height = height > 0 ? height : t.Height,
        Speed = speed,
        TurnRate = turnDegrees,
        StopDistance = 0.4f,
        SlowDistance = 0.8f,
        Avoidance = true,
        Walls = true,
        TurnThenMove = true,
        Reciprocal = true,
        Steer = true,
    };
}

/// <summary>A crowd agent: what the game reads after <see cref="NavCrowd.Update"/> (and feeds back with <see cref="NavCrowd.SetPosition"/>).</summary>
public sealed class NavCrowdAgent
{
    public int Id
    {
        get; internal set;
    }
    public NavCrowdParams Params;
    /// <summary>Feet position (fed back from the character after its step; integrated by the crowd in <see cref="NavCrowd.Integrate"/> mode).</summary>
    public Vector3 Position;
    /// <summary>Measured horizontal velocity (from successive positions).</summary>
    public Vector3 Velocity;
    /// <summary>The output: horizontal velocity to hand the character controller this tick (<c>character.Move(Wish, …)</c>).</summary>
    public Vector3 Wish;
    /// <summary>Facing (radians, atan2(x, z) — WYRDMARK's yaw).</summary>
    public float Yaw;
    public NavAgentState State;
    public Vector3 Target;
    public bool HasTarget;
    public NavPathStatus PathStatus => Path.Status;
    public readonly NavPathResult Path = new();
    /// <summary>Index of the path point being walked to.</summary>
    public int Corner;
    /// <summary>The TS stuck clock (moved &lt; 20 % of expected), its continuous immobile time, and the longest so far.</summary>
    public float StuckTime, ImmobileTime, MaxImmobile;
    /// <summary>Immobile with the way ahead clear of other agents (stuck on geometry, not queuing behind the crowd), and its longest.</summary>
    public float StuckClearTime, MaxStuckClear;
    /// <summary>Set for one update when the stuck rule fired: hop if grounded (TS <c>vel.y = 6</c>), and maybe smash what blocks.</summary>
    public bool WantsHop, Blocked;
    /// <summary>On a link: its id (auto: tile-local; game: <see cref="NavLinkHandle.Id"/>), type, progress 0..1, and where the body
    /// should be now (teleport the character there, or animate).</summary>
    public int Link = -1; public NavLinkType LinkType; public bool GameLink; public float LinkT;
    public Vector3 LinkFrom, LinkTo, LinkPosition;
    /// <summary>The link finished this update: put the body at <see cref="LinkTo"/> (physics mode: teleport the character).</summary>
    public bool Landed;
    public int Replans;

    internal float Avoid, ReplanCooldown, ValidateTimer, WallTimer, TurnTime;
    internal bool NeedPath;
    internal Vector3 PlannedTarget, PrevPos, WallPos;
    internal readonly Vector4[] Walls = new Vector4[NavCrowd.MaxWalls];   // (ax, az, bx, bz)
    internal readonly Vector2[] WallOut = new Vector2[NavCrowd.MaxWalls];  // outward normal (from the walkable side)
    internal int WallCount;
    /// <summary>The mesh walls this agent steers against (debug views): count, and each wall's ends (XZ) and outward normal.</summary>
    public int Walls2D => WallCount;
    public (Vector2 A, Vector2 B, Vector2 Out) Wall(int i) => (new Vector2(Walls[i].X, Walls[i].Y), new Vector2(Walls[i].Z, Walls[i].W), WallOut[i]);
    internal int Slot;
    internal readonly List<(long Key, int Stamp)> CorridorTiles = new(32);
    // an asynchronous replan: computed on the workers between two updates, applied at the start of the next one
    internal readonly NavPathResult Pending = new();
    internal bool PendingOk, Removed;
    internal Vector3 PendingFrom, PendingTarget;
}

/// <summary>Stats of a crowd (plain fields).</summary>
public sealed class NavCrowdStats
{
    public int Agents, Walking, OnLink, Arrived, Failed, Partial;
    public int ReplansLast; public long Replans;
    public double PathMs, SteerMs, UpdateMs, UpdateMsMax;
    /// <summary>Main-thread wait for the previous update's replans (0 when they finished during the frame).</summary>
    public double PathWaitMs;
    public float MaxImmobile, MaxStuckClear;
    public long AllocatedBytes;
}

/// <summary>
/// Crowd steering on a <see cref="NavWorld"/>.
/// <code>
/// var crowd = new NavCrowd(nav);
/// int id = crowd.Add(spawn, yaw, NavCrowdParams.For(nav.Types[deer], speed: def.walk, turnDegrees: def.turn));
/// crowd.SetTarget(id, goal);
/// // each sim tick: positions from the characters, then steer, then move the characters
/// crowd.SetPosition(id, character.Position);
/// crowd.Update(dt);
/// character.Move(crowd[id].Wish, crowd[id].WantsHop &amp;&amp; character.Grounded ? 6 : 0);
/// </code>
/// </summary>
public sealed class NavCrowd
{
    public const int MaxWalls = 12, MaxNeighbours = 10;
    public readonly NavWorld Nav;
    public readonly NavCrowdStats Stats = new();
    /// <summary>Move agents here (no physics: benches, servers far from players): position += wish × dt, height from the mesh.</summary>
    public bool Integrate;
    [Range(0.5f, 20f)] public float NeighbourDistance = 5f;
    [Range(0.1f, 10f)] public float TimeHorizon = 1.6f;
    [Range(0.1f, 10f)] public float WallHorizon = 0.6f;
    /// <summary>ORCA horizon (s) against neighbours that stand still and do not yield (arrived, idle, scripted).</summary>
    [Range(0.1f, 10f)] public float StaticHorizon = 0.5f;
    /// <summary>Wall scan radius around an agent (m).</summary>
    [Range(0.5f, 10f)] public float WallRange = 2.5f;
    /// <summary>Path queries per update at most (run in parallel on the job workers); the rest wait for the next update. The
    /// default count is fixed, so a crowd steps the same way on every machine (deterministic).</summary>
    public int MaxReplansPerUpdate = 24;
    /// <summary>Optional wall-time budget (ms) of an update's replans (0 = off: the fixed count, deterministic). When set, the count is
    /// planned from the measured cost of recent queries (an unreachable goal explores the whole loaded world), between
    /// <see cref="MinReplansPerUpdate"/> and <see cref="MaxReplansPerUpdate"/> — smoother frames, timing-dependent results.</summary>
    [Range(0f, 20f)] public float ReplanBudgetMs = 0f;
    public int MinReplansPerUpdate = 4;
    private double _queryMsAvg = 0.05;
    private long _queryTicks; private int _queryCount;
    /// <summary>Golden-angle nudge (m/s) that breaks perfectly symmetric standoffs (deterministic, by agent id).</summary>
    public float SymmetryBreaking = 0.05f;
    /// <summary>WYRDMARK's stuck rule: moved &lt; this fraction of speed × dt …</summary>
    public float StuckFraction = 0.2f;
    /// <summary>… for this long (s) → sidestep, hop request, replan.</summary>
    public float StuckSeconds = 0.8f;
    /// <summary>Sidestep angle (radians, decays at 1.5/s): TS <c>avoid = ±1.2</c>.</summary>
    public float SidestepAngle = 1.2f;

    private NavCrowdAgent?[] _agents = new NavCrowdAgent?[64];
    private readonly List<NavCrowdAgent> _list = new();
    private int _nextId = 1;
    private readonly Dictionary<int, NavCrowdAgent> _byId = new();
    // snapshots (read by every worker) and the grid
    private Vector2[] _pos = new Vector2[64], _vel = new Vector2[64];
    private float[] _rad = new float[64];
    private byte[] _flags = new byte[64];   // 1 active obstacle, 2 reciprocal (yields), 4 walking
    private int[] _next = new int[64];
    private int[] _gridHead = new int[4096]; private long[] _gridKey = new long[4096]; private int[] _gridStamp = new int[4096]; private int _gstamp;
    private readonly List<NavCrowdAgent> _replan = new(256), _inFlight = new(256);
    private BdvEngine.JobHandle _pathJob;
    /// <summary>Replans run on the job workers BETWEEN updates (scheduled at the end of one, applied at the start of the next): the main
    /// thread never waits for path queries unless a batch overruns a whole tick. Deterministic either way (results always land on
    /// the next update). False: replans run inside the update (the main thread waits).</summary>
    public bool AsyncReplans = true;
    private float _dt;
    private readonly Action<int, int> _steerFn, _pathFn;

    public NavCrowd(NavWorld nav)
    {
        Nav = nav;
        nav.WarmQueries();   // the main thread helps run replan chunks: its scratch exists before the first hot update
        _steerFn = SteerRange;
        _pathFn = PathRange;
    }

    public int Count => _list.Count;
    public NavCrowdAgent this[int id] => _byId[id];
    public bool TryGet(int id, out NavCrowdAgent a) => _byId.TryGetValue(id, out a!);
    public IReadOnlyList<NavCrowdAgent> Agents => _list;

    public int Add(Vector3 position, float yaw, in NavCrowdParams p)
    {
        var a = new NavCrowdAgent { Id = _nextId++, Params = p, Position = position, PrevPos = position, Yaw = yaw, State = NavAgentState.Idle };
        if (a.Params.TurnRate <= 0)
            a.Params.TurnRate = 300;
        if (a.Params.SlowDistance <= 0)
            a.Params.SlowDistance = 0.8f;
        a.Slot = _list.Count;
        _list.Add(a);
        _byId[a.Id] = a;
        Grow(_list.Count);
        return a.Id;
    }

    public void Remove(int id)
    {
        if (!_byId.Remove(id, out var a))
            return;
        if (_pathJob.IsValid)
            _pathJob.Complete();   // its query may be writing this agent's pending path
        a.Removed = true;
        int i = a.Slot, last = _list.Count - 1;
        _list[i] = _list[last];
        _list[i].Slot = i;
        _list.RemoveAt(last);
    }

    public void SetTarget(int id, Vector3 target)
    {
        var a = _byId[id];
        a.Target = target;
        a.HasTarget = true;
        if (a.State is NavAgentState.Idle or NavAgentState.Arrived or NavAgentState.Failed || Vector3.DistanceSquared(target, a.PlannedTarget) > 0.25f)
        {
            a.NeedPath = true;
            a.ReplanCooldown = 0;
            if (a.State != NavAgentState.OnLink)
                a.State = NavAgentState.Walking;
        }
    }
    public void SetSpeed(int id, float speed) => _byId[id].Params.Speed = speed;
    public void Stop(int id)
    {
        var a = _byId[id];
        a.HasTarget = false;
        a.State = NavAgentState.Idle;
        a.Path.Clear();
        a.Wish = default;
    }
    /// <summary>The character's feet after its physics step (every tick, before <see cref="Update"/>).</summary>
    public void SetPosition(int id, Vector3 p) => _byId[id].Position = p;

    private void Grow(int n)
    {
        if (_pos.Length >= n)
            return;
        int c = Math.Max(n, _pos.Length * 2);
        Array.Resize(ref _pos, c);
        Array.Resize(ref _vel, c);
        Array.Resize(ref _rad, c);
        Array.Resize(ref _flags, c);
        Array.Resize(ref _next, c);
        int g = 1;
        while (g < c * 4)
            g <<= 1;
        if (g > _gridHead.Length)
        {
            _gridHead = new int[g];
            _gridKey = new long[g];
            _gridStamp = new int[g];
        }
    }

    // ═════════════════════════════ the update ═════════════════════════════

    /// <summary>One crowd tick: replans (parallel), steering (parallel), then (in <see cref="Integrate"/> mode) movement.</summary>
    public void Update(float dt)
    {
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();
        _dt = MathF.Max(dt, 1e-4f);
        long tw = Stopwatch.GetTimestamp();
        ApplyPending();
        Stats.PathWaitMs = (Stopwatch.GetTimestamp() - tw) * 1000.0 / Stopwatch.Frequency;
        int n = _list.Count;
        // measured velocities + snapshot + grid
        _gstamp++;
        float cell = MathF.Max(1f, NeighbourDistance);
        for (int i = 0; i < n; i++)
        {
            var a = _list[i];
            var mv = (a.Position - a.PrevPos) / _dt;
            a.Velocity = new Vector3(mv.X, 0, mv.Z);
            if (a.State != NavAgentState.OnLink && Vector3.DistanceSquared(a.Position, a.PrevPos) > 100f)
                a.NeedPath = a.HasTarget;   // teleported
            _pos[i] = new Vector2(a.Position.X, a.Position.Z);
            _vel[i] = new Vector2(a.Velocity.X, a.Velocity.Z);
            _rad[i] = a.Params.Radius;
            // only agents that steer this tick yield: an arrived / idle / scripted one is a post the others go round entirely
            bool yields = a.Params.Reciprocal && a.Params.Steer && a.Params.Avoidance
                          && (a.State == NavAgentState.Walking || (a.State == NavAgentState.Arrived && a.HasTarget && a.Path.Status == NavPathStatus.Complete));
            _flags[i] = (byte)((a.State != NavAgentState.OnLink ? 1 : 0) | (yields ? 2 : 0) | (a.State == NavAgentState.Walking ? 4 : 0));
            long key = ((long)(int)MathF.Floor(_pos[i].X / cell) << 32) | (uint)(int)MathF.Floor(_pos[i].Y / cell);
            int slot = GridSlot(key, insert: true);
            _next[i] = _gridHead[slot];
            _gridHead[slot] = i;
        }
        // which agents need a path (as many as the budget allows: planned from the measured query cost)
        _replan.Clear();
        int threads = BdvEngine.Jobs.Workers + 1;
        int replanCap = ReplanBudgetMs > 0 ? Math.Clamp((int)(ReplanBudgetMs * threads / Math.Max(0.005, _queryMsAvg)), MinReplansPerUpdate, MaxReplansPerUpdate) : MaxReplansPerUpdate;
        for (int i = 0; i < n; i++)
        {
            var a = _list[i];
            if (!a.Params.Steer || !a.HasTarget || a.State == NavAgentState.OnLink)
                continue;
            if (a.State == NavAgentState.Arrived && a.Path.Status == NavPathStatus.Complete)
                continue;
            a.ReplanCooldown -= _dt;
            a.ValidateTimer -= _dt;
            if (!a.NeedPath && a.ValidateTimer <= 0)
            {
                a.ValidateTimer = 0.5f;
                if (!CorridorValid(a))
                    a.NeedPath = true;                               // a tile it walks through was rebuilt
                else if (a.Path.Status == NavPathStatus.Partial && a.ReplanCooldown <= 0)
                    a.NeedPath = true;   // keep extending
                else if (Vector3.DistanceSquared(a.Target, a.PlannedTarget) > MathF.Max(0.25f, 0.01f * Vector3.DistanceSquared(a.Position, a.Target)))
                    a.NeedPath = true;
            }
            if (a.NeedPath && (a.ReplanCooldown <= 0 || a.Path.Count == 0) && _replan.Count < replanCap)
                _replan.Add(a);
        }
        long t1 = Stopwatch.GetTimestamp();
        Stats.ReplansLast = _replan.Count;
        Stats.Replans += _replan.Count;
        if (!AsyncReplans && _replan.Count > 0)
        {
            StartReplans();
            _pathJob.Complete();
            ApplyPending();
        }
        long t2 = Stopwatch.GetTimestamp();
        BdvEngine.Jobs.For(n, 16, _steerFn);
        long t3 = Stopwatch.GetTimestamp();
        if (AsyncReplans && _replan.Count > 0)
            StartReplans();   // the workers plan while the game steps physics and renders
        // apply (serial): integration, counters
        int walking = 0, onLink = 0, arrived = 0, failed = 0, partial = 0;
        float maxImm = 0;
        for (int i = 0; i < n; i++)
        {
            var a = _list[i];
            a.PrevPos = a.Position;
            if (Integrate && a.Params.Steer)
                IntegrateAgent(a);
            switch (a.State)
            {
                case NavAgentState.Walking:
                    walking++;
                    break;
                case NavAgentState.OnLink:
                    onLink++;
                    break;
                case NavAgentState.Arrived:
                    arrived++;
                    break;
                case NavAgentState.Failed:
                    failed++;
                    break;
            }
            if (a.Path.Status == NavPathStatus.Partial)
                partial++;
            if (a.MaxImmobile > maxImm)
                maxImm = a.MaxImmobile;
            if (a.MaxStuckClear > Stats.MaxStuckClear)
                Stats.MaxStuckClear = a.MaxStuckClear;
        }
        Stats.Agents = n;
        Stats.Walking = walking;
        Stats.OnLink = onLink;
        Stats.Arrived = arrived;
        Stats.Failed = failed;
        Stats.Partial = partial;
        Stats.MaxImmobile = maxImm;
        double f = 1000.0 / Stopwatch.Frequency;
        Stats.PathMs = (t2 - t1) * f;
        Stats.SteerMs = (t3 - t2) * f;
        Stats.UpdateMs = (Stopwatch.GetTimestamp() - t0) * f;
        if (Stats.UpdateMs > Stats.UpdateMsMax)
            Stats.UpdateMsMax = Stats.UpdateMs;
        Stats.AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - a0;
    }

    private int GridSlot(long key, bool insert)
    {
        int mask = _gridHead.Length - 1;
        int h = (int)((ulong)(key * unchecked((long)0x9E3779B97F4A7C15UL)) >> 40) & mask;
        for (int i = h; ; i = (i + 1) & mask)
        {
            if (_gridStamp[i] != _gstamp)
            {
                if (!insert)
                    return -1;
                _gridStamp[i] = _gstamp;
                _gridKey[i] = key;
                _gridHead[i] = -1;
                return i;
            }
            if (_gridKey[i] == key)
                return i;
        }
    }

    private bool CorridorValid(NavCrowdAgent a)
    {
        int type = a.Params.Type;
        foreach (var (k, st) in a.CorridorTiles)
            if (!Nav.TryGetTile(type, k, out var t) || t.Stamp != st)
                return false;
        return true;
    }

    /// <summary>Main thread: hand the selected agents' queries to the workers (inputs captured now).</summary>
    private void StartReplans()
    {
        _inFlight.Clear();
        foreach (var a in _replan)
        {
            a.NeedPath = false;
            a.ReplanCooldown = 0.75f;
            a.Replans++;
            a.PlannedTarget = a.Target;
            a.PendingTarget = a.Target;
            a.PendingFrom = a.Position;
            _inFlight.Add(a);
        }
        _queryTicks = 0;
        _queryCount = 0;
        _pathJob = BdvEngine.Jobs.ScheduleFor(_inFlight.Count, 2, _pathFn, priority: BdvEngine.JobPriority.High);
    }

    /// <summary>Main thread: wait for the replans (normally done) and install their paths.</summary>
    private void ApplyPending()
    {
        if (!_pathJob.IsValid)
            return;
        _pathJob.Complete();
        _pathJob = default;
        if (_queryCount > 0)
            _queryMsAvg = _queryMsAvg * 0.8 + 0.2 * (_queryTicks * 1000.0 / Stopwatch.Frequency / _queryCount);
        foreach (var a in _inFlight)
        {
            if (a.Removed || !a.HasTarget)
                continue;
            if (Vector3.DistanceSquared(a.Target, a.PendingTarget) > 1e-6f)
            {
                a.NeedPath = true;
                a.ReplanCooldown = 0;
                continue;
            }   // retargeted meanwhile
            if (a.State == NavAgentState.OnLink)
            {
                a.NeedPath = true;
                continue;
            }
            Install(a);
        }
        _inFlight.Clear();
    }

    private void PathRange(int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            var a = _inFlight[i];
            var opt = new NavQueryOptions { LinkFlags = a.Params.LinkFlags };
            long q0 = Stopwatch.GetTimestamp();
            a.PendingOk = Nav.FindPath(a.Params.Type, a.PendingFrom, a.PendingTarget, a.Pending, opt);
            Interlocked.Add(ref _queryTicks, Stopwatch.GetTimestamp() - q0);
            Interlocked.Increment(ref _queryCount);
        }
    }

    private void Install(NavCrowdAgent a)
    {
        {
            bool ok = a.PendingOk;
            var src = a.Pending;
            var dst = a.Path;
            dst.Points.Clear();
            dst.Points.AddRange(src.Points);
            dst.Corridor.Clear();
            dst.Corridor.AddRange(src.Corridor);
            dst.Status = src.Status;
            dst.Expanded = src.Expanded;
            dst.CoarseExpanded = src.CoarseExpanded;
            dst.Hierarchical = src.Hierarchical;
            a.Corner = a.Path.Count > 1 ? 1 : 0;
            a.CorridorTiles.Clear();
            long lastKey = long.MinValue;
            foreach (var r in a.Path.Corridor)
            {
                if (r.TileKey == lastKey)
                    continue;
                lastKey = r.TileKey;
                bool seen = false;
                foreach (var (k, _) in a.CorridorTiles)
                if (k == lastKey)
                {
                    seen = true;
                    break;
                }
                if (!seen)
                    a.CorridorTiles.Add((lastKey, r.Stamp));
            }
            if (!ok)
            {
                a.State = NavAgentState.Failed;
                a.ReplanCooldown = 1f;
            }
            else if (a.State != NavAgentState.OnLink)
            {
                // a partial path whose end is where the agent already stands: wait there (replanned as tiles load / edits open a way)
                bool waiting = a.Path.Status == NavPathStatus.Partial && Flat(a.Position, a.Path.Points[^1].Position) <= MathF.Max(0.5f, a.Params.StopDistance + 0.3f);
                a.State = waiting ? NavAgentState.Arrived : NavAgentState.Walking;
            }
        }
    }

    // ═════════════════════════════ steering (workers) ═════════════════════════════

    private void SteerRange(int start, int end)
    {
        Span<OrcaNeighbour> nbs = stackalloc OrcaNeighbour[MaxNeighbours];
        Span<float> nbd = stackalloc float[MaxNeighbours];
        Span<OrcaLine> walls = stackalloc OrcaLine[MaxWalls];
        Span<OrcaLine> lines = stackalloc OrcaLine[MaxWalls + MaxNeighbours];
        Span<OrcaLine> proj = stackalloc OrcaLine[MaxWalls + MaxNeighbours];
        for (int i = start; i < end; i++)
            Steer(_list[i], i, nbs, nbd, walls, lines, proj);
    }

    private void Steer(NavCrowdAgent a, int self, Span<OrcaNeighbour> nbs, Span<float> nbd, Span<OrcaLine> walls, Span<OrcaLine> lines, Span<OrcaLine> proj)
    {
        float dt = _dt;
        a.WantsHop = false;
        a.Blocked = false;
        if (!a.Params.Steer)
        {
            a.Wish = default;
            return;
        }
        if (a.State == NavAgentState.OnLink)
        {
            AdvanceLink(a, dt);
            return;
        }
        if (a.State == NavAgentState.Arrived && a.HasTarget && a.Path.Status == NavPathStatus.Complete && a.Params.Avoidance)
        {
            Yield(a, self, nbs, nbd, lines, proj, dt);
            return;
        }
        if (!a.HasTarget || a.State is NavAgentState.Idle or NavAgentState.Arrived || a.Path.Count == 0)
        {
            a.Wish = default;
            a.ImmobileTime = 0;
            a.StuckTime = 0;
            return;
        }
        var pos = a.Position;
        var p2 = new Vector2(pos.X, pos.Z);
        var pts = a.Path.Points;
        // corners: advance past reached ones; a reached link start begins the traversal
        float cornerR = MathF.Max(0.3f, a.Params.Radius * 0.75f);
        while (a.Corner < pts.Count - 1)
        {
            var c = pts[a.Corner];
            float d = Flat(pos, c.Position);
            if (c.IsLinkStart && a.Corner + 1 < pts.Count)
            {
                if (d <= cornerR)
                {
                    BeginLink(a, c, pts[a.Corner + 1]);
                    AdvanceLink(a, dt);
                    return;
                }
                break;
            }
            if (d > cornerR)
                break;
            a.Corner++;
        }
        var goal = pts[^1].Position;
        bool final = a.Corner >= pts.Count - 1;
        var tp = pts[Math.Min(a.Corner, pts.Count - 1)].Position;
        float distFinal = Flat(pos, a.Path.Status == NavPathStatus.Complete ? a.Target : goal);
        if (final && distFinal <= MathF.Max(0.05f, a.Params.StopDistance))
        {
            a.State = NavAgentState.Arrived;
            a.Wish = default;
            a.ImmobileTime = 0;
            a.StuckTime = 0;
            a.StuckClearTime = 0;
            return;
        }   // partial: waits at its end
        var to = new Vector2(tp.X - pos.X, tp.Z - pos.Z);
        float dist = to.Length();
        Vector2 dir = dist > 1e-5f ? to / dist : new Vector2(MathF.Sin(a.Yaw), MathF.Cos(a.Yaw));
        if (a.Avoid != 0)
            dir = Rotate(dir, a.Avoid);
        float speed = a.Params.Speed;
        if (final && dist < a.Params.SlowDistance)
            speed *= dist / a.Params.SlowDistance;      // TS: out *= dist / 0.8
        var pref = dir * speed;
        if (SymmetryBreaking > 0)
        {
            float ang = a.Id * 2.399963f;
            pref += new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * SymmetryBreaking;
        }

        // neighbours (nearest MaxNeighbours within range)
        int nn = 0;
        if (a.Params.Avoidance)
        {
            float range = NeighbourDistance, r2 = range * range, cell = MathF.Max(1f, NeighbourDistance);
            int cx0 = (int)MathF.Floor((p2.X - range) / cell), cx1 = (int)MathF.Floor((p2.X + range) / cell);
            int cz0 = (int)MathF.Floor((p2.Y - range) / cell), cz1 = (int)MathF.Floor((p2.Y + range) / cell);
            for (int cz = cz0; cz <= cz1; cz++)
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int slot = GridSlot(((long)cx << 32) | (uint)cz, insert: false);
                    if (slot < 0)
                        continue;
                    for (int j = _gridHead[slot]; j >= 0; j = _next[j])
                    {
                        if (j == self || (_flags[j] & 1) == 0)
                            continue;
                        float d2 = Vector2.DistanceSquared(p2, _pos[j]);
                        if (d2 > r2)
                            continue;
                        // insertion into the nearest-N list
                        int at = nn < MaxNeighbours ? nn : MaxNeighbours;
                        while (at > 0 && nbd[at - 1] > d2)
                            at--;
                        if (at >= MaxNeighbours)
                            continue;
                        int last = Math.Min(nn, MaxNeighbours - 1);
                        for (int k = last; k > at; k--)
                        {
                            nbs[k] = nbs[k - 1];
                            nbd[k] = nbd[k - 1];
                        }
                        nbs[at] = new OrcaNeighbour(_pos[j], _vel[j], _rad[j], (_flags[j] & 2) != 0);
                        nbd[at] = d2;
                        if (nn < MaxNeighbours)
                            nn++;
                    }
                }
        }
        // walls of the mesh near the agent
        int nw = 0;
        if (a.Params.Walls)
        {
            a.WallTimer -= dt;
            if (a.WallTimer <= 0 || Vector3.DistanceSquared(pos, a.WallPos) > 0.25f)
                CollectWalls(a);
            for (int k = 0; k < a.WallCount && nw < walls.Length; k++)
            {
                var w = a.Walls[k];
                var s0 = new Vector2(w.X, w.Y);
                var s1 = new Vector2(w.Z, w.W);
                var c = ClosestOnSegment(p2, s0, s1);
                var dv = p2 - c;
                float d = dv.Length();
                if (d > WallRange || d < 1e-4f)
                    continue;
                // one-sided: a wall holds an agent on the walkable side; one pushed past it (into the eroded band by the crowd)
                // must be free to come back, never pinned outside
                if (Vector2.Dot(dv, a.WallOut[k]) > 0f)
                    continue;
                walls[nw++] = Orca.WallLine(dv / d, d, 0.02f, WallHorizon);
            }
        }
        var v = nn == 0 && nw == 0 ? pref : Orca.ComputeVelocity(p2, new Vector2(a.Velocity.X, a.Velocity.Z), a.Params.Radius, pref, a.Params.Speed,
                                                              nbs[..nn], walls[..nw], TimeHorizon, dt, lines, proj, StaticHorizon);
        // gait
        float vl = v.Length();
        if (a.Params.TurnThenMove)
        {
            if (vl > 1e-3f)
            {
                float want = MathF.Atan2(v.X, v.Y);
                float d = WrapPi(want - a.Yaw), stepA = a.Params.TurnRate * MathF.PI / 180f * dt;
                a.Yaw += MathF.Abs(d) < stepA ? d : MathF.Sign(d) * stepA;
                float fwd = MathF.Max(0f, MathF.Cos(want - a.Yaw));
                a.Wish = new Vector3(MathF.Sin(a.Yaw), 0, MathF.Cos(a.Yaw)) * (vl * fwd);
            }
            else
                a.Wish = default;
        }
        else
        {
            a.Wish = new Vector3(v.X, 0, v.Y);
            if (vl > 1e-3f)
                a.Yaw = MathF.Atan2(v.X, v.Y);
        }
        // the stuck rule (TS): moved < 20 % of what the speed promised. A creature turning in place towards its heading with nobody
        // around is not stuck (a troll turns 180° in 2.6 s at 70°/s; a sidestep mid-turn re-aims it and the turn never finishes);
        // in a press of bodies the sidestep is what unjams it, as in TS
        float moved = Flat(a.Position, a.PrevPos);
        float turnRad = MathF.Max(0.1f, a.Params.TurnRate * MathF.PI / 180f);
        bool facingNow = !a.Params.TurnThenMove || MathF.Abs(WrapPi(MathF.Atan2(pref.X, pref.Y) - a.Yaw)) < 0.5f;
        bool still = speed > 0.05f && moved < speed * dt * 0.1f;
        if (still && !facingNow)
            a.TurnTime += dt;
        else
            a.TurnTime = 0;
        bool turningTooLong = a.TurnTime > MathF.PI / turnRad + 0.5f;     // longer than a half-turn takes: something is wrong
        bool crowded = false, pressed = false;
        for (int k = 0; k < nn; k++)
        {
            var rel = nbs[k].Position - p2;
            float rl = rel.Length(), touch = a.Params.Radius + nbs[k].Radius + 0.8f;
            if (rl < touch)
            {
                pressed = true;
                if (Vector2.Dot(rel, dir) > 0)
                    crowded = true;
            }
        }
        if (speed > 0.05f && moved < speed * dt * StuckFraction && (facingNow || turningTooLong || pressed))
            a.StuckTime += dt;
        else
            a.StuckTime = MathF.Max(0, a.StuckTime - dt);
        // immobile = wants to move, faces where it wants to go (or has turned for longer than a half-turn takes), does not move
        bool facing = facingNow || turningTooLong;
        if (still && facing)
        {
            a.ImmobileTime += dt;
            if (a.ImmobileTime > a.MaxImmobile)
                a.MaxImmobile = a.ImmobileTime;
            if (!crowded)
            {
                a.StuckClearTime += dt;
                if (a.StuckClearTime > a.MaxStuckClear)
                    a.MaxStuckClear = a.StuckClearTime;
            }
            else
                a.StuckClearTime = 0;
        }
        else if (!still)
        {
            a.ImmobileTime = 0;
            a.StuckClearTime = 0;
        }
        if (a.StuckTime > StuckSeconds)
        {
            a.Avoid = ((a.Id * 2654435761u + (uint)a.Replans) & 1) == 0 ? -SidestepAngle : SidestepAngle;
            a.StuckTime = 0;
            a.WantsHop = true;
            a.Blocked = true;
            a.NeedPath = true;
            a.ReplanCooldown = 0;
        }
        if (a.Avoid != 0)
        {
            a.Avoid *= 1 - dt * 1.5f;
            if (MathF.Abs(a.Avoid) < 0.01f)
                a.Avoid = 0;
        }
    }

    /// <summary>An arrived agent still takes part in avoidance (RVO2 / DetourCrowd): when walking agents come close it steps aside
    /// (ORCA with "stay where you are" as the preferred velocity, a slow direct shuffle, no turning first) and drifts back to its
    /// spot afterwards; alone it stands still.</summary>
    private void Yield(NavCrowdAgent a, int self, Span<OrcaNeighbour> nbs, Span<float> nbd, Span<OrcaLine> lines, Span<OrcaLine> proj, float dt)
    {
        a.ImmobileTime = 0;
        a.StuckTime = 0;
        a.StuckClearTime = 0;
        var p2 = new Vector2(a.Position.X, a.Position.Z);
        float reach = a.Params.Radius + 2.5f;
        int nn = 0;
        bool walker = false;
        int cx0 = (int)MathF.Floor((p2.X - reach) / MathF.Max(1f, NeighbourDistance)), cx1 = (int)MathF.Floor((p2.X + reach) / MathF.Max(1f, NeighbourDistance));
        int cz0 = (int)MathF.Floor((p2.Y - reach) / MathF.Max(1f, NeighbourDistance)), cz1 = (int)MathF.Floor((p2.Y + reach) / MathF.Max(1f, NeighbourDistance));
        for (int cz = cz0; cz <= cz1; cz++)
            for (int cx = cx0; cx <= cx1; cx++)
            {
                int slot = GridSlot(((long)cx << 32) | (uint)cz, insert: false);
                if (slot < 0)
                    continue;
                for (int j = _gridHead[slot]; j >= 0 && nn < MaxNeighbours; j = _next[j])
                {
                    if (j == self || (_flags[j] & 1) == 0)
                        continue;
                    float d = Vector2.Distance(p2, _pos[j]);
                    if (d > reach + _rad[j])
                        continue;
                    if ((_flags[j] & 4) != 0)
                        walker = true;
                    nbs[nn] = new OrcaNeighbour(_pos[j], _vel[j], _rad[j], (_flags[j] & 2) != 0);
                    nbd[nn++] = d * d;
                }
            }
        var home = new Vector2(a.Target.X - p2.X, a.Target.Z - p2.Y);
        float hl = home.Length();
        if (!walker && hl < 0.3f)
        {
            a.Wish = default;
            return;
        }
        float shuffle = MathF.Min(1.5f, a.Params.Speed);
        var pref = hl > 1e-4f ? home / hl * MathF.Min(shuffle, hl) : default;
        var v = Orca.ComputeVelocity(p2, new Vector2(a.Velocity.X, a.Velocity.Z), a.Params.Radius, pref, shuffle, nbs[..nn], ReadOnlySpan<OrcaLine>.Empty, TimeHorizon, dt, lines, proj, StaticHorizon);
        a.Wish = v.LengthSquared() < 0.01f ? default : new Vector3(v.X, 0, v.Y);
    }

    private void CollectWalls(NavCrowdAgent a)
    {
        a.WallPos = a.Position;
        a.WallTimer = 0.3f;
        a.WallCount = 0;
        int type = a.Params.Type;
        var t = Nav.Types[type];
        float R = WallRange, y = a.Position.Y;
        float ts = Nav.Settings.TileSize;
        int tx0 = (int)MathF.Floor((a.Position.X - R) / ts), tx1 = (int)MathF.Floor((a.Position.X + R) / ts);
        int tz0 = (int)MathF.Floor((a.Position.Z - R) / ts), tz1 = (int)MathF.Floor((a.Position.Z + R) / ts);
        Span<float> dist = stackalloc float[MaxWalls];
        var p2 = new Vector2(a.Position.X, a.Position.Z);
        for (int tz = tz0; tz <= tz1; tz++)
            for (int tx = tx0; tx <= tx1; tx++)
            {
                if (!Nav.TryGetTile(type, tx, tz, out var tile))
                    continue;
                for (int p = 0; p < tile.Polys.Length; p++)
                {
                    ref readonly var poly = ref tile.Polys[p];
                    if (poly.MaxY < y - t.Height || poly.MinY > y + t.Height)
                        continue;
                    tile.PolyRect(p, out float x0, out float z0, out float x1, out float z1);
                    if (x1 < p2.X - R || x0 > p2.X + R || z1 < p2.Y - R || z0 > p2.Y + R)
                        continue;
                    for (int e = poly.FirstEdge, end = e + poly.EdgeCount; e < end; e++)
                    {
                        ref readonly var ed = ref tile.Edges[e];
                        bool wall = ed.Neighbor == -2;
                        if (ed.Neighbor == -1 && !Nav.TryGetTile(type, tx + (ed.Side == 0 ? -1 : ed.Side == 2 ? 1 : 0), tz + (ed.Side == 1 ? 1 : ed.Side == 3 ? -1 : 0), out _))
                            wall = true;
                        if (!wall)
                            continue;
                        tile.EdgeEnds(p, e, out var ea, out var eb);
                        var s0 = new Vector2(ea.X, ea.Z);
                        var s1 = new Vector2(eb.X, eb.Z);
                        float d = Vector2.Distance(p2, ClosestOnSegment(p2, s0, s1));
                        if (d > R)
                            continue;
                        int at = a.WallCount < MaxWalls ? a.WallCount : MaxWalls;
                        while (at > 0 && dist[at - 1] > d)
                            at--;
                        if (at >= MaxWalls)
                            continue;
                        int last = Math.Min(a.WallCount, MaxWalls - 1);
                        for (int k = last; k > at; k--)
                        {
                            a.Walls[k] = a.Walls[k - 1];
                            a.WallOut[k] = a.WallOut[k - 1];
                            dist[k] = dist[k - 1];
                        }
                        a.Walls[at] = new Vector4(s0.X, s0.Y, s1.X, s1.Y);
                        dist[at] = d;
                        a.WallOut[at] = ed.Side switch
                        {
                            0 => new Vector2(-1, 0),
                            1 => new Vector2(0, 1),
                            2 => new Vector2(1, 0),
                            _ => new Vector2(0, -1)
                        };
                        if (a.WallCount < MaxWalls)
                            a.WallCount++;
                    }
                }
            }
    }

    private void BeginLink(NavCrowdAgent a, NavPathPoint start, NavPathPoint end)
    {
        a.State = NavAgentState.OnLink;
        a.Link = start.Link;
        a.LinkType = start.LinkType;
        a.GameLink = start.GameLink;
        a.LinkFrom = a.Position;
        a.LinkTo = end.Position;
        a.LinkT = 0;
        a.LinkPosition = a.Position;
        a.StuckTime = 0;
        a.ImmobileTime = 0;
        LinkStarted?.Invoke(a);
    }

    /// <summary>Raised (on a worker thread, inside <see cref="Update"/>) when an agent starts a link — a door to open, a jump clip to play.
    /// Keep the handler thread-safe and short (set a flag; act after Update).</summary>
    public event Action<NavCrowdAgent>? LinkStarted;

    private void AdvanceLink(NavCrowdAgent a, float dt)
    {
        float span = MathF.Max(0.05f, Vector3.Distance(a.LinkFrom, a.LinkTo));
        float sp = MathF.Max(2f, a.Params.Speed);
        a.LinkT = MathF.Min(1, a.LinkT + sp * dt / span);
        var p = Vector3.Lerp(a.LinkFrom, a.LinkTo, a.LinkT);
        if (a.LinkType == NavLinkType.Jump)
            p.Y += MathF.Sin(a.LinkT * MathF.PI) * (0.4f + 0.25f * span);
        else if (a.LinkType == NavLinkType.Drop)
        {
            // walk off the lip, then fall: horizontal first, the height mostly in the second half
            float h = a.LinkT < 0.5f ? 0 : (a.LinkT - 0.5f) * 2;
            p.Y = a.LinkFrom.Y + (a.LinkTo.Y - a.LinkFrom.Y) * h * h;
        }
        a.LinkPosition = p;
        var flat = new Vector3(a.LinkTo.X - a.LinkFrom.X, 0, a.LinkTo.Z - a.LinkFrom.Z);
        if (flat.LengthSquared() > 1e-6f)
            a.Yaw = MathF.Atan2(flat.X, flat.Z);
        a.Wish = flat / span * sp;
        if (a.LinkT >= 1)
        {
            a.State = NavAgentState.Walking;
            a.Link = -1;
            a.Corner = Math.Min(a.Corner + 1, a.Path.Count - 1);
            a.Landed = true;
        }
    }

    private void IntegrateAgent(NavCrowdAgent a)
    {
        if (a.State == NavAgentState.OnLink)
        {
            a.Position = a.LinkPosition;
            return;
        }
        if (a.Landed)
        {
            a.Position = a.LinkTo;
            a.Landed = false;
            return;
        }
        if (a.Wish.LengthSquared() < 1e-10f)
            return;
        var to = a.Position + a.Wish * _dt;
        int type = a.Params.Type;
        if (Nav.Raycast(type, a.Position, to, out var hit))
            a.Position = hit;
        else
        {
            // slide along the wall: keep the component that stays on the mesh
            var dx = new Vector3(to.X, a.Position.Y, a.Position.Z);
            var dz = new Vector3(a.Position.X, a.Position.Y, to.Z);
            if (Nav.Raycast(type, a.Position, dx, out var hx))
                a.Position = hx;
            else if (Nav.Raycast(type, a.Position, dz, out var hz))
                a.Position = hz;
        }
    }

    private static float Flat(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X, dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
    private static Vector2 Rotate(Vector2 v, float ang)
    {
        // WYRDMARK rotates the direction about +Y by `avoid` (three's applyAxisAngle): x' = x cos + z sin, z' = −x sin + z cos
        float c = MathF.Cos(ang), s = MathF.Sin(ang);
        return new Vector2(v.X * c + v.Y * s, -v.X * s + v.Y * c);
    }
    private static float WrapPi(float d)
    {
        while (d > MathF.PI)
            d -= MathF.Tau;
        while (d < -MathF.PI)
            d += MathF.Tau;
        return d;
    }
    private static Vector2 ClosestOnSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        float l2 = ab.LengthSquared();
        if (l2 < 1e-12f)
            return a;
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / l2, 0, 1);
        return a + ab * t;
    }
}
