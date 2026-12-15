// [wyrdmark-nav] The streamed, tiled navigation world: agent types, tiles per stream chunk built on the job system from
// TerrainData + Physics3D static colliders (+ game sources), incremental rebuilds of only the touched tiles (terrain edits,
// building, demolishing), game links (doors, ladders), area volumes, and the thread-safe queries (NavQuery).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using BdvEngine.Physics3D;
using BdvEngine.Streaming;

namespace BdvEngine.Navigation;

/// <summary>Stats of a <see cref="NavWorld"/> (plain fields: the editor reads them).</summary>
public sealed class NavStats
{
    public int ResidentTiles, Tiles, InFlight, Dirty;
    public long Builds, Rebuilds, Installs, Discarded, Faults, DirtyMarks, Queries, PathQueries;
    /// <summary>Tile build cost on the worker (all types of a cell size): last / average / max ms.</summary>
    public double BuildMsLast, BuildMsAvg, BuildMsMax, RasterMsAvg;
    /// <summary>Edit → rebuilt tile installed: last / max ms (wall time, includes waiting for a worker).</summary>
    public double RebuildLatencyMs, RebuildLatencyMaxMs;
    /// <summary>Last rebuild's CPU time on its worker (ms) and the delay between a build finishing and its install (ms: the latency the
    /// navigation itself adds, at most one <see cref="NavWorld.Update"/> interval).</summary>
    public double RebuildCpuMs, RebuildCpuMaxMs, InstallDelayMs, InstallDelayMaxMs;
    /// <summary>Main-thread CPU time of the last <see cref="NavWorld.Update"/> (ms) and its max.</summary>
    public double UpdateCpuMs, UpdateCpuMsMax;
    /// <summary>Main-thread cost of the last <see cref="NavWorld.Update"/> (install + schedule), ms; and the max seen.</summary>
    public double UpdateMs, UpdateMsMax;
    public long Bytes;
    public int Polys, Links;
}

/// <summary>Agent types sharing a cell size (one rasterisation per tile) and the margin (cells) their builds read around a tile.</summary>
public sealed class NavCellGroup
{
    public float CellSize
    {
        get; internal set;
    }
    public int Border
    {
        get; internal set;
    }
    public int[] Types { get; internal set; } = Array.Empty<int>();
}

/// <summary>A stream-layer payload: one tile's builds (every cell-size group) prepared on a worker.</summary>
public sealed class NavStreamTile
{
    internal NavBuildJob?[] Jobs = Array.Empty<NavBuildJob?>();
    internal int Version;
}

/// <summary>
/// Navigation for an open world. One per simulation world (client and server alike: everything here is in BdvEngine.Core).
/// <code>
/// var nav = new NavWorld(new NavWorldSettings { TileSize = 32, SeaLevel = 0 }) { Terrain = terrainData, Physics = physics };
/// int deer = nav.AddType(new NavAgentType { Name = "medium", Radius = 0.45f, Height = 2.2f }).Index;
/// streamer.Add(nav.StreamLayer("nav", radius: 160));            // tiles follow the WorldStreamer chunks (or nav.RequestArea)
/// nav.Update();                                                 // every tick on the main / sim thread: installs builds, schedules rebuilds
/// nav.FindPath(deer, from, to, path);                           // any thread (AI jobs)
/// </code>
/// Edits rebuild automatically: <see cref="TerrainData.Edited"/> (dig, raise, level) and <see cref="PhysicsWorld3D.StaticChanged"/>
/// (a building piece placed or demolished, a tree felled) mark the tiles they touch; the next <see cref="Update"/> schedules
/// them, the old tile stays in use until the new one is installed (paths never see a hole).
/// </summary>
public sealed class NavWorld : IDisposable
{
    public readonly NavWorldSettings Settings;
    public readonly NavStats Stats = new();
    public string Name = "nav";
    private readonly List<NavAgentType> _types = new();
    public IReadOnlyList<NavAgentType> Types => _types;
    /// <summary>Game geometry sources (read on workers).</summary>
    public readonly List<INavGeometrySource> Sources = new();

    internal readonly List<NavCellGroup> Groups = new();
    /// <summary>Types grouped by cell size: one rasterisation per tile per group.</summary>
    public IReadOnlyList<NavCellGroup> CellGroups => Groups;
    internal ConcurrentDictionary<long, NavTile>[] Tiles = Array.Empty<ConcurrentDictionary<long, NavTile>>();

    private TerrainData? _terrain;
    private PhysicsWorld3D? _physics;
    private readonly ConcurrentDictionary<long, int> _versions = new();
    private sealed class TileState
    {
        public int Tx, Tz, Refs, InstalledVersion = -1;
        public bool Streamed;
        public NavBuildJob?[] InFlight = Array.Empty<NavBuildJob?>();
        public bool Dirty;
        public long DirtySince;   // Stopwatch timestamp of the first mark since the last install (latency)
        public bool Rebuild;      // the dirty mark came from an edit (stats), not a first build
    }
    private readonly Dictionary<long, TileState> _state = new();
    private readonly List<long> _dirty = new();
    private readonly HashSet<long> _dirtySet = new();
    private readonly List<NavBuildJob> _running = new();
    private NavAreaVolume[] _areas = Array.Empty<NavAreaVolume>();
    private INavGeometrySource[] _sources = Array.Empty<INavGeometrySource>();
    private int _sourceCount = -1;
    private bool _frozen;

    public NavWorld(NavWorldSettings? settings = null)
    {
        Settings = settings ?? new NavWorldSettings();
    }

    public static long Key(int tx, int tz) => ((long)tx << 32) | (uint)tz;
    public static (int X, int Z) Unkey(long k) => ((int)(k >> 32), (int)(uint)k);

    // ───────────────────────────── setup ─────────────────────────────

    /// <summary>The ground: heights for the tile builds (any thread) and edits (<see cref="TerrainData.Edited"/>) that rebuild tiles.</summary>
    public TerrainData? Terrain
    {
        get => _terrain;
        set
        {
            if (_terrain != null)
                _terrain.Edited -= OnTerrainEdited;
            _terrain = value;
            if (value != null)
                value.Edited += OnTerrainEdited;
        }
    }

    /// <summary>The physics world whose static colliders (<see cref="NavWorldSettings.PhysicsMask"/>) block, and whose static changes
    /// rebuild tiles.</summary>
    public PhysicsWorld3D? Physics
    {
        get => _physics;
        set
        {
            if (_physics != null)
                _physics.StaticChanged -= OnStaticChanged;
            _physics = value;
            if (value != null)
                value.StaticChanged += OnStaticChanged;
        }
    }

    /// <summary>Register an agent type (before the first tile is built). Types of equal <see cref="NavAgentType.CellSize"/> share one
    /// rasterisation per tile.</summary>
    public NavAgentType AddType(NavAgentType t)
    {
        if (_frozen)
            throw new InvalidOperationException("[nav] add agent types before tiles are built");
        if (_types.Count >= 64)
            throw new InvalidOperationException("[nav] at most 64 agent types");
        t.Index = _types.Count;
        _types.Add(t);
        int g = Groups.FindIndex(x => MathF.Abs(x.CellSize - t.CellSize) < 1e-5f);
        if (g < 0)
        {
            Groups.Add(new NavCellGroup { CellSize = t.CellSize });
            g = Groups.Count - 1;
        }
        var grp = Groups[g];
        grp.Types = [.. grp.Types, t.Index];
        t.Group = g;
        // margin: erosion + a ring of trust + cross-border jumps (up to 1.5 m)
        int erode = (int)MathF.Ceiling(t.Radius / t.CellSize - 1e-4f);
        int jump = t.AutoLinks ? (int)MathF.Ceiling(MathF.Min(1.5f, MathF.Max(t.JumpDistance, 2 * t.Radius + 1f)) / t.CellSize) : 0;
        grp.Border = Math.Max(grp.Border, erode + 3 + jump);
        var tiles = new ConcurrentDictionary<long, NavTile>[_types.Count];
        Array.Copy(Tiles, tiles, Tiles.Length);
        tiles[t.Index] = new ConcurrentDictionary<long, NavTile>();
        Tiles = tiles;
        return t;
    }

    /// <summary>The smallest registered type of <paramref name="medium"/> a body of this radius and height fits (else the largest).</summary>
    public int TypeFor(float radius, float height, NavMedium medium = NavMedium.Land)
    {
        int best = -1, largest = -1;
        for (int i = 0; i < _types.Count; i++)
        {
            var t = _types[i];
            if (t.Medium != medium || !t.Selectable)
                continue;
            if (largest < 0 || t.Radius > _types[largest].Radius)
                largest = i;
            if (t.Radius + 1e-4f >= radius && t.Height + 1e-4f >= height && (best < 0 || t.Radius < _types[best].Radius))
                best = i;
        }
        return best >= 0 ? best : largest;
    }

    /// <summary>Margin (m) around a tile whose geometry its build reads (the widest group's).</summary>
    public float Margin
    {
        get
        {
            float m = 0;
            foreach (var g in Groups)
                m = MathF.Max(m, g.Border * g.CellSize);
            return m;
        }
    }

    // ───────────────────────────── residency ─────────────────────────────

    /// <summary>A <see cref="StreamLayer"/> whose chunks are this world's tiles (chunk size = <see cref="NavWorldSettings.TileSize"/>):
    /// add it to the game's <see cref="WorldStreamer"/>. Prepare builds every type's tile on a worker, Build installs it.</summary>
    public StreamLayer<NavStreamTile> StreamLayer(string id = "nav", float radius = 160f, JobPriority? priority = null)
    {
        var layer = new StreamLayer<NavStreamTile>
        {
            Id = id,
            ChunkSize = Settings.TileSize,
            Radius = radius,
            JobPriority = priority ?? Settings.BuildPriority,
            Create = static () => new NavStreamTile(),
        };
        layer.Prepare = (c, d, ct) =>
        {
            if (ct.IsCancelled)
                return;
            var jobs = new NavBuildJob?[Groups.Count];
            int ver = _versions.TryGetValue(Key(c.X, c.Z), out var v) ? v : 0;
            for (int g = 0; g < Groups.Count; g++)
            {
                if (ct.IsCancelled)
                    return;
                var job = MakeJob(c.X, c.Z, g, ver);
                job.Streamed = true;
                job.Run();
                jobs[g] = job;
            }
            d.Jobs = jobs;
            d.Version = ver;
        };
        layer.Build = (c, d, b) =>
        {
            var st = State(c.X, c.Z, create: true)!;
            st.Refs++;
            st.Streamed = true;
            foreach (var j in d.Jobs)
            if (j != null)
                Install(st, j);
            if (st.InstalledVersion < 0 || CurrentVersion(st) > d.Version)
                MarkTileDirty(st, rebuild: false);
            return true;
        };
        layer.Release = (c, d) => Unref(c.X, c.Z);
        layer.Reset = static d => { d.Jobs = Array.Empty<NavBuildJob?>(); d.Version = 0; };
        return layer;
    }

    /// <summary>Keep tile (tx, tz) resident (refcounted; tools and servers without a streamer). Built by the next <see cref="Update"/>.</summary>
    public void Request(int tx, int tz)
    {
        var st = State(tx, tz, create: true)!;
        st.Refs++;
        if (st.Refs == 1 && st.InstalledVersion < 0)
            MarkTileDirty(st, rebuild: false);
    }

    public void Release(int tx, int tz) => Unref(tx, tz);

    /// <summary>Request every tile overlapping a disc (XZ).</summary>
    public int RequestArea(Vector3 center, float radius)
    {
        int n = 0;
        float ts = Settings.TileSize;
        int x0 = (int)MathF.Floor((center.X - radius) / ts), x1 = (int)MathF.Floor((center.X + radius) / ts);
        int z0 = (int)MathF.Floor((center.Z - radius) / ts), z1 = (int)MathF.Floor((center.Z + radius) / ts);
        for (int z = z0; z <= z1; z++)
        for (int x = x0; x <= x1; x++)
        {
            Request(x, z);
            n++;
        }
        return n;
    }

    /// <summary>Build everything requested and dirty now (load screens, teleports, tests): schedules, waits, installs.</summary>
    public void BuildNow()
    {
        int cap = Settings.MaxBuildsInFlight;
        Settings.MaxBuildsInFlight = int.MaxValue;   // everything at once: the job graph spreads it over its workers
        try
        {
            for (int guard = 0; guard < 10000; guard++)
            {
                Update();
                if (_running.Count == 0 && _dirty.Count == 0)
                    return;
                foreach (var j in _running.ToArray())
                    j.Handle.Complete();
            }
        }
        finally { Settings.MaxBuildsInFlight = cap; }
    }

    /// <summary>True when no build is queued or running.</summary>
    public bool Idle => _running.Count == 0 && _dirty.Count == 0;

    private TileState? State(int tx, int tz, bool create)
    {
        long k = Key(tx, tz);
        if (_state.TryGetValue(k, out var st))
            return st;
        if (!create)
            return null;
        _frozen = true;
        st = new TileState { Tx = tx, Tz = tz, InFlight = new NavBuildJob?[Groups.Count] };
        _state[k] = st;
        return st;
    }

    private void Unref(int tx, int tz)
    {
        long k = Key(tx, tz);
        if (!_state.TryGetValue(k, out var st))
            return;
        if (--st.Refs > 0)
            return;
        foreach (var j in st.InFlight)
        if (j != null)
            BdvEngine.Jobs.Cancel(j.Handle);
        _state.Remove(k);
        if (_dirtySet.Remove(k))
            _dirty.Remove(k);
        for (int t = 0; t < Tiles.Length; t++)
            Tiles[t].TryRemove(k, out _);
        _versions.TryRemove(k, out _);
    }

    private int CurrentVersion(TileState st) => _versions.TryGetValue(Key(st.Tx, st.Tz), out var v) ? v : 0;

    // ───────────────────────────── edits → dirty tiles ─────────────────────────────

    private void OnTerrainEdited(TerrainEditEvent e)
        => MarkDirty(new Vector3(e.Rect.X0 - 1, float.MinValue, e.Rect.Z0 - 1), new Vector3(e.Rect.X1 + 1, float.MaxValue, e.Rect.Z1 + 1));

    private void OnStaticChanged(PhysicsWorld3D w, BodyHandle body, Vector3 min, Vector3 max)
    {
        // only bodies the builds rasterise (the mask's groups, not sensors): terrain heightfield swaps are the terrain's business
        if (w.IsAlive(body) && (w.FilterOf(body).Group & Settings.PhysicsMask) == 0)
            return;
        MarkDirty(min, max);
    }

    /// <summary>The geometry inside this world box changed: every resident tile whose build reads it (its margin included) is
    /// rebuilt by the next <see cref="Update"/>. Called automatically for terrain edits and static physics changes; call it for
    /// changes of your own <see cref="Sources"/>. Main / sim thread.</summary>
    public void MarkDirty(Vector3 min, Vector3 max)
    {
        Stats.DirtyMarks++;
        if (_state.Count == 0)
            return;
        float m = Margin + 0.5f, ts = Settings.TileSize;
        int x0 = (int)MathF.Floor((min.X - m) / ts), x1 = (int)MathF.Floor((max.X + m) / ts);
        int z0 = (int)MathF.Floor((min.Z - m) / ts), z1 = (int)MathF.Floor((max.Z + m) / ts);
        if ((long)(x1 - x0 + 1) * (z1 - z0 + 1) > _state.Count * 4L)
        {
            foreach (var st in _state.Values)
            if (st.Tx >= x0 && st.Tx <= x1 && st.Tz >= z0 && st.Tz <= z1)
                Touch(st);
            return;
        }
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
                if (_state.TryGetValue(Key(x, z), out var st))
                    Touch(st);
    }

    private void Touch(TileState st)
    {
        _versions.AddOrUpdate(Key(st.Tx, st.Tz), 1, static (_, v) => v + 1);
        MarkTileDirty(st, rebuild: st.InstalledVersion >= 0);
    }

    private void MarkTileDirty(TileState st, bool rebuild)
    {
        long k = Key(st.Tx, st.Tz);
        if (!st.Dirty)
        {
            st.Dirty = true;
            st.DirtySince = Stopwatch.GetTimestamp();
        }
        st.Rebuild |= rebuild;
        if (_dirtySet.Add(k))
            _dirty.Add(k);
    }

    // ───────────────────────────── areas and game links ─────────────────────────────

    /// <summary>Stamp an area on the surface inside a volume (doors, roads, no-go). Rebuilds the tiles it touches.</summary>
    public NavAreaVolume AddArea(NavAreaVolume v)
    {
        _areas = [.. _areas, v];
        var (lo, hi) = v.Bounds();
        MarkDirty(new Vector3(lo.X, v.MinY, lo.Y), new Vector3(hi.X, v.MaxY, hi.Y));
        return v;
    }

    public void RemoveArea(NavAreaVolume v)
    {
        int i = Array.IndexOf(_areas, v);
        if (i < 0)
            return;
        var list = _areas.ToList();
        list.RemoveAt(i);
        _areas = list.ToArray();
        var (lo, hi) = v.Bounds();
        MarkDirty(new Vector3(lo.X, v.MinY, lo.Y), new Vector3(hi.X, v.MaxY, hi.Y));
    }

    internal sealed class GameLink
    {
        public int Id; public NavLinkDesc D; public volatile bool Enabled; public long StartTile, EndTile;
    }
    private readonly Dictionary<int, GameLink> _gameLinks = new();
    internal readonly ConcurrentDictionary<long, GameLink[]> LinksByTile = new();
    private int _nextLink = 1;

    /// <summary>Add a game link (door, ladder, teleporter): no rebuild — queries resolve its ends on the meshes of each type.</summary>
    public NavLinkHandle AddLink(in NavLinkDesc d)
    {
        var l = new GameLink { Id = _nextLink++, D = d, Enabled = d.Enabled };
        if (l.D.CostMultiplier <= 0)
            l.D.CostMultiplier = 1.5f;
        if (l.D.SnapRadius <= 0)
            l.D.SnapRadius = 1.5f;
        float ts = Settings.TileSize;
        l.StartTile = Key((int)MathF.Floor(d.Start.X / ts), (int)MathF.Floor(d.Start.Z / ts));
        l.EndTile = Key((int)MathF.Floor(d.End.X / ts), (int)MathF.Floor(d.End.Z / ts));
        _gameLinks[l.Id] = l;
        Bucket(l.StartTile, l, add: true);
        if (d.Bidirectional && l.EndTile != l.StartTile)
            Bucket(l.EndTile, l, add: true);
        return new NavLinkHandle(l.Id);
    }

    public void SetLinkEnabled(NavLinkHandle h, bool enabled)
    {
        if (_gameLinks.TryGetValue(h.Id, out var l))
            l.Enabled = enabled;
    }
    public bool IsLinkEnabled(NavLinkHandle h) => _gameLinks.TryGetValue(h.Id, out var l) && l.Enabled;
    public void RemoveLink(NavLinkHandle h)
    {
        if (!_gameLinks.Remove(h.Id, out var l))
            return;
        Bucket(l.StartTile, l, add: false);
        Bucket(l.EndTile, l, add: false);
    }
    internal GameLink? GetGameLink(int id) => _gameLinks.TryGetValue(id, out var l) ? l : null;
    /// <summary>A game link's description (for traversal: an agent on a door link).</summary>
    public bool TryGetLink(NavLinkHandle h, out NavLinkDesc d)
    {
        if (_gameLinks.TryGetValue(h.Id, out var l))
        {
            d = l.D;
            return true;
        }
        d = default;
        return false;
    }
    public int GameLinkCount => _gameLinks.Count;

    private void Bucket(long tile, GameLink l, bool add)
    {
        LinksByTile.AddOrUpdate(tile, add ? [l] : Array.Empty<GameLink>(), (_, arr) =>
        {
            if (add)
                return arr.Contains(l) ? arr : [.. arr, l];
            return arr.Where(x => x != l).ToArray();
        });
    }

    // ───────────────────────────── the tick ─────────────────────────────

    /// <summary>Main / sim thread, once per tick: installs finished builds (an O(1) swap per tile and type), then schedules the dirty
    /// tiles (at most <see cref="NavWorldSettings.MaxBuildsInFlight"/> running).</summary>
    public void Update()
    {
        long t0 = Stopwatch.GetTimestamp();
        double c0 = ThreadCpu.Ms();
        for (int i = _running.Count - 1; i >= 0; i--)
        {
            var j = _running[i];
            if (!j.Handle.IsCompleted)
                continue;
            _running.RemoveAt(i);
            long k = Key(j.Tx, j.Tz);
            if (!_state.TryGetValue(k, out var st) || st.InFlight[j.Group] != j)
            {
                Stats.Discarded++;
                continue;
            }
            st.InFlight[j.Group] = null;
            if (j.Error != null)
            {
                Stats.Faults++;
                if (Stats.Faults <= 4)
                    Console.Error.WriteLine($"[nav] tile {j.Tx},{j.Tz} build failed: {j.Error}");
                continue;
            }
            if (j.DoneAt != 0)
            {
                double delay = (t0 - j.DoneAt) * 1000.0 / Stopwatch.Frequency;   // finished on its worker → this Update picked it up
                Stats.InstallDelayMs = Math.Max(0, delay);
                if (delay > Stats.InstallDelayMaxMs)
                    Stats.InstallDelayMaxMs = delay;
            }
            Install(st, j);
            if (CurrentVersion(st) > j.InputVersion)
                MarkTileDirty(st, rebuild: true);   // edited while it built: again
        }
        if (_dirty.Count > 0)
        {
            int cap = Settings.MaxBuildsInFlight > 0 ? Settings.MaxBuildsInFlight : Math.Max(2, BdvEngine.Jobs.GraphWorkers);
            for (int i = 0; i < _dirty.Count && _running.Count < cap;)
            {
                long k = _dirty[i];
                if (!_state.TryGetValue(k, out var st))
                {
                    _dirty.RemoveAt(i);
                    _dirtySet.Remove(k);
                    continue;
                }
                bool busy = false;
                foreach (var f in st.InFlight)
                    busy |= f != null;
                if (busy)
                {
                    i++;
                    continue;
                }        // one build at a time per tile: the newer edit waits for it
                _dirty.RemoveAt(i);
                _dirtySet.Remove(k);
                int ver = CurrentVersion(st);
                st.Dirty = false;
                var prio = st.Rebuild ? Settings.RebuildPriority : Settings.BuildPriority;
                for (int g = 0; g < Groups.Count; g++)
                {
                    var job = MakeJob(st.Tx, st.Tz, g, ver);
                    job.Streamed = !st.Rebuild;
                    job.DirtySince = st.DirtySince;
                    job.IsRebuild = st.Rebuild;
                    st.InFlight[g] = job;
                    job.Handle = BdvEngine.Jobs.Run(NavBuildJob.RunFn, job, priority: prio);
                    _running.Add(job);
                }
                st.Rebuild = false;
            }
        }
        Stats.InFlight = _running.Count;
        Stats.Dirty = _dirty.Count;
        Stats.ResidentTiles = _state.Count;
        Stats.UpdateMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        if (Stats.UpdateMs > Stats.UpdateMsMax)
            Stats.UpdateMsMax = Stats.UpdateMs;
        Stats.UpdateCpuMs = ThreadCpu.Ms() - c0;
        if (Stats.UpdateCpuMs > Stats.UpdateCpuMsMax)
            Stats.UpdateCpuMsMax = Stats.UpdateCpuMs;
    }

    private NavBuildJob MakeJob(int tx, int tz, int group, int version)
    {
        if (_sourceCount != Sources.Count)
        {
            _sources = Sources.ToArray();
            _sourceCount = Sources.Count;
        }
        return new NavBuildJob { World = this, Tx = tx, Tz = tz, Group = group, InputVersion = version, Types = Groups[group].Types, Areas = _areas, Sources = _sources };
    }

    private void Install(TileState st, NavBuildJob j)
    {
        long k = Key(st.Tx, st.Tz);
        if (j.Error != null)
        {
            Stats.Faults++;
            return;
        }
        if (j.InputVersion < st.InstalledVersion)
        {
            Stats.Discarded++;
            return;
        }   // an older build finishing late
        foreach (var r in j.Results)
        {
            if (r == null)
                continue;
            if (Tiles[r.Type].TryGetValue(k, out var old))
            {
                Stats.Bytes -= old.Bytes;
                Stats.Polys -= old.PolyCount;
                Stats.Links -= old.LinkCount;
                Stats.Tiles--;
            }
            Tiles[r.Type][k] = r;
            Stats.Bytes += r.Bytes;
            Stats.Polys += r.PolyCount;
            Stats.Links += r.LinkCount;
            Stats.Tiles++;
        }
        st.InstalledVersion = Math.Max(st.InstalledVersion, j.InputVersion);
        Stats.Installs++;
        Stats.Builds++;
        if (j.IsRebuild)
        {
            Stats.Rebuilds++;
            Stats.RebuildCpuMs = j.CpuMs;
            if (j.CpuMs > Stats.RebuildCpuMaxMs)
                Stats.RebuildCpuMaxMs = j.CpuMs;
            double lat = (Stopwatch.GetTimestamp() - j.DirtySince) * 1000.0 / Stopwatch.Frequency;
            Stats.RebuildLatencyMs = lat;
            if (lat > Stats.RebuildLatencyMaxMs)
                Stats.RebuildLatencyMaxMs = lat;
        }
        Stats.BuildMsLast = j.TotalMs;
        if (j.TotalMs > Stats.BuildMsMax)
            Stats.BuildMsMax = j.TotalMs;
        Stats.BuildMsAvg = Stats.BuildMsAvg == 0 ? j.TotalMs : Stats.BuildMsAvg * 0.95 + j.TotalMs * 0.05;
        Stats.RasterMsAvg = Stats.RasterMsAvg == 0 ? j.RasterMs : Stats.RasterMsAvg * 0.95 + j.RasterMs * 0.05;
        TileInstalled?.Invoke(st.Tx, st.Tz);
    }

    /// <summary>Raised on the main thread after tile (tx, tz) got a new build (every type of a cell size).</summary>
    public event Action<int, int>? TileInstalled;

    // ───────────────────────────── tiles ─────────────────────────────

    /// <summary>The resident tile (tx, tz) of a type (any thread).</summary>
    public bool TryGetTile(int type, int tx, int tz, out NavTile tile) => Tiles[type].TryGetValue(Key(tx, tz), out tile!);
    public bool TryGetTile(int type, long key, out NavTile tile) => Tiles[type].TryGetValue(key, out tile!);
    /// <summary>The tile under a world point.</summary>
    public bool TryGetTileAt(int type, float x, float z, out NavTile tile)
    {
        float ts = Settings.TileSize;
        return Tiles[type].TryGetValue(Key((int)MathF.Floor(x / ts), (int)MathF.Floor(z / ts)), out tile!);
    }
    /// <summary>Every resident tile of a type (a snapshot enumeration: debug views, stats).</summary>
    public IEnumerable<NavTile> TilesOf(int type) => Tiles[type].Values;
    public bool IsResident(int tx, int tz) => _state.ContainsKey(Key(tx, tz));
    /// <summary>A polygon reference is still valid (its tile is resident with the same build stamp).</summary>
    public bool IsValid(int type, NavPolyRef r) => r.IsValid && Tiles[type].TryGetValue(r.TileKey, out var t) && t.Stamp == r.Stamp && r.Poly < t.PolyCount;

    // ───────────────────────────── queries (any thread) ─────────────────────────────

    /// <summary>A path for agent type <paramref name="type"/> (thread-safe: AI jobs call it in parallel). Hierarchical over tile
    /// components when the ends are <see cref="NavWorldSettings.HierarchicalTiles"/> or more tiles apart; partial (to the nearest
    /// reachable point) when the goal is unreachable or not loaded.</summary>
    public bool FindPath(int type, Vector3 start, Vector3 end, NavPathResult path, in NavQueryOptions options = default)
    {
        Interlocked.Increment(ref Stats.PathQueries);
        return NavQuery.Get(this).FindPath(type, start, end, path, options);
    }

    /// <summary>The nearest walkable point within <paramref name="radius"/> (horizontal) and <paramref name="maxDy"/> (vertical).</summary>
    public bool FindNearest(int type, Vector3 p, out NavPolyRef poly, out Vector3 point, float radius = 2f, float maxDy = 3f)
        => NavQuery.Get(this).Nearest(type, p, radius, maxDy, out poly, out point);

    /// <summary>Walk straight from <paramref name="from"/> towards <paramref name="to"/> on the mesh: false when a wall or a ledge is
    /// crossed first (<paramref name="hit"/> = where). Line-of-walk for AI (charge, flee, shortcut a corner).</summary>
    public bool Raycast(int type, Vector3 from, Vector3 to, out Vector3 hit) => NavQuery.Get(this).Raycast(type, from, to, out hit);

    /// <summary>Allocate the calling thread's query scratch now (~1 MB at the default node budget), so its first query in a hot
    /// path allocates nothing. Workers warm on their first query.</summary>
    public void WarmQueries() => NavQuery.Get(this).Warm();

    /// <summary>Can <paramref name="b"/> be reached from <paramref name="a"/> at all (the coarse graph only: microseconds)?</summary>
    public bool IsReachable(int type, Vector3 a, Vector3 b) => NavQuery.Get(this).Reachable(type, a, b);

    /// <summary>Detach from the terrain and physics events, cancel queued builds and WAIT for running ones (they read the physics
    /// world): dispose the NavWorld — and Clear a WorldStreamer hosting its layer — before the PhysicsWorld3D.</summary>
    public void Dispose()
    {
        Terrain = null;
        Physics = null;
        foreach (var j in _running)
            BdvEngine.Jobs.Cancel(j.Handle);
        foreach (var j in _running)
        {
            try
            {
                j.Handle.Complete();
            }
            catch { }
        }
        _running.Clear();
        _dirty.Clear();
        _dirtySet.Clear();
    }

    /// <summary>One line for logs / the editor.</summary>
    public string Describe() => $"nav '{Name}': {_types.Count} types, {Stats.ResidentTiles} tiles resident ({Stats.Tiles} built, {Stats.Polys} polys, {Stats.Links} links, {Stats.Bytes / 1024} KB), " +
                                $"builds {Stats.Builds} (rebuilds {Stats.Rebuilds}), build {Stats.BuildMsAvg:F2} ms avg / {Stats.BuildMsMax:F1} max, in flight {Stats.InFlight}, dirty {Stats.Dirty}";
}
