// [net] NetReplication, host side: the object table, per-client views (relevancy, priority accumulators, baselines), the
// snapshot build (serial capture + interest grid, then one job per client), acks (packet hook or explicit), owned objects.
using System.Diagnostics;
using System.Numerics;

namespace BdvEngine.Net;

public sealed partial class NetReplication
{
    // ── host data ──

    private sealed class HObj
    {
        public NetIdentity Id = null!;
        public uint NetId;
        public NetLayout Layout = null!;
        public int W;
        public uint[] Cur = null!;
        public Vector3 Pos;
        public float Radius, Weight;
        public bool Alive, Always, Remote;
        public int OwnerId;
        public string Kind = "";
        public double LastOwned = double.NaN, LastCorrection = double.NegativeInfinity;
        public double CurTime;   // [wyrdmark-netzones] host time the authority captured Cur at (relayed with each entry)
        // [wyrdmark-netzones] hand-over and inputs
        public bool HandingOver, InputListed;
        public int HandoverTarget = int.MinValue, OwnedTick = int.MinValue;
        public double HandoverStart;
        public uint InputSeq;
        public List<PendingInput>? Inputs;
    }

    private struct View
    {
        public float Acc;
        public int AckedTick, LastSentTick, SpawnTick, NackTick;
        public uint NetId;
        public sbyte AckedEntry;
        public byte Head, Count;
        public bool Rel, NeedFull;
    }

    private struct PartRec
    {
        public long RefStart; public int Tick, RefCount; public ushort Seq; public bool Used, Acked;
    }

    private const int PartRing = 1024, RefCap = 1 << 14, MaxPartsPerTick = 48;   // refs: ~3 s of in-flight entries at 64 KB/s

    private sealed class CView
    {
        public NetPlayer Player = null!;
        public NetConnection Conn = null!;
        public View[] V = Array.Empty<View>();
        public uint[]?[] Hist = Array.Empty<uint[]?>();
        public int[]?[] HistTick = Array.Empty<int[]?>();
        public int[] Stamp = Array.Empty<int>();
        public int[] Rel = new int[64], Want = new int[64], Cand = new int[256];
        public int RelCount, WantCount;
        public int[] Seen = null!;
        public int SeenStamp;
        public float[] Key = new float[256];
        public int[] Sel = new int[256];
        public uint[] SelKey = new uint[256];
        public int[] Owned = new int[4];
        public int OwnedCount;
        public Vector3 Focus;
        public uint InputAck;
        public ushort TimeOffset;   // capture time − tick time, 0.1 ms
        public int SpawnAcked = -1;
        public int ResendTicks = 4;
        public double Credit;
        public double Debt;   // [wyrdmark-netzones] bytes other streams spent since the last tick (ChargeBandwidth)
        // this tick's output
        public byte[] SpawnBuf = new byte[1024];
        public int SpawnLen, SpawnCount;
        public readonly byte[][] Parts = new byte[MaxPartsPerTick][];
        public readonly int[] PartLen = new int[MaxPartsPerTick];
        public readonly ushort[] PartSeq = new ushort[MaxPartsPerTick];
        public int PartCount;
        // acks
        public readonly PartRec[] Recs = new PartRec[PartRing];
        public readonly int[] RefSlot = new int[RefCap], RefEntry = new int[RefCap], RefTick = new int[RefCap];
        public readonly uint[] RefNet = new uint[RefCap];
        public long RefHead;
        public ushort NextPart;
        public readonly Stack<uint[]>?[] Pool = new Stack<uint[]>?[MaxWords + 1];
        public readonly Stack<int[]> TickPool = new();
        public readonly byte[] EntryScratch = new byte[MaxWords * 4 + 16];   // a spawn entry's words
        // stats
        public NetReplicationClientStats S;
        public long WinSnap, WinSpawn;
        public double WinStart = double.NaN;
    }

    private HObj?[] _slots = new HObj?[256];
    private int _slotHigh;
    private readonly Stack<int> _freeSlots = new();
    private readonly List<int> _pendingFree = new();
    private readonly List<int> _remoteSlots = new();
    private readonly Dictionary<uint, int> _slotByNetId = new();
    private uint _nextNetId = 1;
    private readonly List<CView> _clients = new();
    private readonly Dictionary<NetConnection, CView> _clientByConn = new();
    private readonly Dictionary<int, CView> _clientById = new();
    private readonly InterestGrid _grid = new(32f);
    private int[] _always = new int[64];
    private int _alwaysCount;
    private float _maxRadius;
    private int _buildTick;
    private int _stamp;   // relevancy stamps: one per relevancy pass (never 0, never a tick)
    private int _partBytes;
    private readonly Action<int, int> _buildBody, _captureBody;
    private readonly JobSite _buildSite = new("net.snapshots") { MinItems = 128 };
    private int _liveCount;

    /// <summary>Host: replicated objects alive now.</summary>
    public int ObjectCount => Session.IsHost ? _liveCount : _cList.Count;
    /// <summary>Host: milliseconds the last snapshot build took (capture, grid, every client), and whether it ran in parallel.</summary>
    public double LastBuildMs
    {
        get; private set;
    }
    public bool LastBuildParallel
    {
        get; private set;
    }
    /// <summary>Host: clients with a view (connected players other than the host).</summary>
    public int ClientCount => _clients.Count;
    public NetReplicationClientStats GetClientStats(int index) => _clients[index].S;
    /// <summary>Host: how the per-client snapshot builds run: <see cref="NetBuildMode.Adaptive"/> (a <see cref="JobSite"/>:
    /// in parallel while it pays, serial with a back-off when the workers are slow), always serial, or always parallel.</summary>
    public NetBuildMode BuildMode { get; set; } = NetBuildMode.Adaptive;
    /// <summary>Host: the adaptive job site of the snapshot build (parallel runs, back-offs, cost per client).</summary>
    public JobSite SnapshotJobs => _buildSite;

    /// <summary>Host: one client's view of an object, as text (tools, the dev tab).</summary>
    public string DescribeView(NetPlayer player, uint netId)
    {
        if (player.Connection == null || !_clientByConn.TryGetValue(player.Connection, out var c))
            return "no view";
        if (!_slotByNetId.TryGetValue(netId, out int s))
            return "not alive";
        if (s >= c.V.Length)
            return "no slot";
        var v = c.V[s];
        var h = _slots[s]!;
        string same = "";
        if (v.Rel && v.AckedEntry >= 0 && c.Hist[s] != null)
            same = h.Cur.AsSpan(0, h.W).SequenceEqual(c.Hist[s].AsSpan(v.AckedEntry * h.W, h.W)) ? " acked=current" : " acked≠current";
        return $"rel {v.Rel} net {v.NetId} spawn {v.SpawnTick} (client applied {c.SpawnAcked}) acked {v.AckedTick}@{v.AckedEntry}{same} head {v.Head} count {v.Count} lastSent {v.LastSentTick} needFull {v.NeedFull} acc {v.Acc:F2}";
    }

    // ── spawning ──

    /// <summary>Host: replicates <paramref name="obj"/> as <paramref name="kind"/> (a NetIdentity is added if it has none).
    /// <paramref name="owner"/> + <see cref="NetAuthority.Owner"/>: that client moves it and the host validates.</summary>
    public NetIdentity Spawn(SimObject obj, string kind, NetPlayer? owner = null, NetAuthority authority = NetAuthority.Host, bool predicted = false)
    {
        if (!Session.IsHost)
            throw new InvalidOperationException("net: only the host spawns (clients get objects from the host)");
        var k = FindKind(kind) ?? throw new InvalidOperationException($"net: kind '{kind}' is not registered (RegisterKind)");
        var id = obj.GetComponent<NetIdentity>();
        if (id == null)
        {
            id = new NetIdentity();
            obj.AddComponent(id);
        }
        if (id.Slot >= 0)
            throw new InvalidOperationException("net: already spawned");
        id.CollectStates();
        if (id.LayoutAll.Count > MaxWords)
            throw new InvalidOperationException($"net: {kind}: {id.LayoutAll.Count} words > {MaxWords}");
        id.NetId = _nextNetId++;
        id.Kind = kind;
        id.OwnerPlayerId = owner?.Id ?? -1;
        id.Authority = owner == null ? NetAuthority.Host : authority;
        id.Predicted = predicted && id.Authority == NetAuthority.Host && owner != null;
        id.Replication = this;
        if (k.ZoneGoverned)
            id.ZoneGoverned = true;   // [wyrdmark-netzones]
        int slot = _freeSlots.Count > 0 ? _freeSlots.Pop() : _slotHigh++;
        if (slot >= _slots.Length)
            Array.Resize(ref _slots, _slots.Length * 2);
        var h = new HObj
        {
            Id = id,
            NetId = id.NetId,
            Layout = id.LayoutAll,
            W = id.LayoutAll.Count,
            Cur = new uint[Math.Max(1, id.LayoutAll.Count)],
            Radius = id.RelevancyRadius > 0 ? id.RelevancyRadius : (k.Radius > 0 ? k.Radius : DefaultRadius),
            Weight = Math.Max(0.01f, k.Priority * id.Priority),
            Always = id.AlwaysRelevant || k.AlwaysRelevant,
            Remote = owner != null && !owner.IsLocal && id.Authority == NetAuthority.Owner,
            OwnerId = id.OwnerPlayerId,
            Kind = kind,
            Alive = true,
        };
        if (!h.Always && h.Radius > _maxRadius)
            _maxRadius = h.Radius;
        SetupStates(id, authorityHere: !h.Remote);
        CaptureStates(id, h.Cur, Session.HostTime);
        h.Pos = obj.Transform.Position;
        _slots[slot] = h;
        id.Slot = slot;
        _slotByNetId[id.NetId] = slot;
        if (h.Remote)
            _remoteSlots.Add(slot);
        _liveCount++;
        if (id.ZoneGoverned)
            Governed.Add(id);          // [wyrdmark-netzones]
        TrackHit(id, k);
        RecordHit(id, h.Cur.AsSpan(0, h.W), Session.HostTime);
        Spawned?.Invoke(id);
        return id;
    }

    /// <summary>Host: stops replicating <paramref name="obj"/>; it despawns on every client at the next tick. (Unloading the
    /// object does the same.)</summary>
    public void Despawn(SimObject obj)
    {
        var id = obj.GetComponent<NetIdentity>();
        if (id == null || id.Slot < 0 || !Session.IsHost)
            return;
        var h = _slots[id.Slot];
        if (h == null || !h.Alive)
            return;
        h.Alive = false;
        _slotByNetId.Remove(h.NetId);
        if (h.Remote)
            _remoteSlots.Remove(id.Slot);
        // [wyrdmark-netzones] hand-over, inputs, lag compensation
        if (h.HandingOver)
        {
            h.HandingOver = false;
            id.HandingOver = false;
            _handing.Remove(id.Slot);
        }
        if (h.Inputs != null)
        {
            foreach (var p in h.Inputs)
                Recycle(p);
            h.Inputs.Clear();
        }
        if (id.ZoneGoverned)
            Governed.Remove(id);
        HitHistory?.Untrack(h.NetId);
        _pendingFree.Add(id.Slot);
        id.Slot = -1;
        _liveCount--;
        Despawned?.Invoke(id);
        id.Replication = null;
    }

    /// <summary>Host: the replicated object with this net id (alive), else null.</summary>
    public NetIdentity? Find(uint netId)
    {
        if (Session.IsHost)
            return _slotByNetId.TryGetValue(netId, out int s) ? _slots[s]?.Id : null;
        return _cobjs.TryGetValue(netId, out var o) ? o.Id : null;
    }

    /// <summary>Host: changes an object's owner (and authority).</summary>
    public void SetOwner(NetIdentity id, NetPlayer? owner, NetAuthority authority = NetAuthority.Owner)
    {
        if (!Session.IsHost || id.Slot < 0)
            return;
        var h = _slots[id.Slot]!;
        // the respawn carries the state as it is NOW (the host may have just written it for the new owner: a hand-over), not
        // the last tick's capture; a remote owner's words are already its latest
        if (!h.Remote)
        {
            CaptureStates(id, h.Cur, Session.HostTime);
            h.Pos = id.Owner.Transform.Position;
        }
        id.OwnerPlayerId = owner?.Id ?? -1;
        id.Authority = owner == null ? NetAuthority.Host : authority;
        bool remote = owner != null && !owner.IsLocal && id.Authority == NetAuthority.Owner;
        if (remote != h.Remote)
        {
            if (remote)
                _remoteSlots.Add(id.Slot);
            else
                _remoteSlots.Remove(id.Slot);
        }
        h.Remote = remote;
        h.OwnerId = id.OwnerPlayerId;
        SetupStates(id, authorityHere: !remote);
        // clients learn the new owner through a fresh spawn: a new net id despawns the old one from every view and spawns this
        _slotByNetId.Remove(h.NetId);
        h.NetId = id.NetId = _nextNetId++;
        _slotByNetId[id.NetId] = id.Slot;
    }

    // ── clients ──

    private void HostAddClient(NetPlayer p)
    {
        if (p.Connection == null || _clientById.ContainsKey(p.Id))
            return;
        var c = new CView { Player = p, Conn = p.Connection, Seen = new int[_grid.BucketCount] };
        c.S.Player = p;
        Grow(c, _slots.Length);
        _clients.Add(c);
        _clientByConn[p.Connection] = c;
        _clientById[p.Id] = c;
    }

    private void HostRemoveClient(NetPlayer p)
    {
        if (!_clientById.TryGetValue(p.Id, out var c))
            return;
        _clients.Remove(c);
        _clientById.Remove(p.Id);
        _clientByConn.Remove(c.Conn);
        // [wyrdmark-netzones] what it simulated for its zones passes to the host now (NetZones hands it on); never despawned
        for (int s = 0; s < _slotHigh; s++)
        {
            var h = _slots[s];
            if (h == null || !h.Alive)
                continue;
            if (h.HandingOver && h.HandoverTarget == p.Id)
                h.HandoverTarget = HostAuthority;
            if (!h.Id.ZoneGoverned || h.OwnerId != p.Id)
                continue;
            if (!h.HandingOver)
            {
                h.HandingOver = true;
                h.Id.HandingOver = true;
                _handing.Add(s);
            }
            h.HandoverTarget = HostAuthority;
            Grant(h, default, double.IsNaN(h.LastOwned) ? Session.HostTime : h.LastOwned, forced: true, hostWasAuthority: false);
        }
        if (!DespawnOwnedOnLeave)
        {
            for (int s = 0; s < _slotHigh; s++)
            {
                var h = _slots[s];
                if (h != null && h.Alive && h.OwnerId == p.Id && !h.Id.ZoneGoverned)
                    SetOwner(h.Id, null);
            }
            return;
        }
        for (int s = 0; s < _slotHigh; s++)
        {
            var h = _slots[s];
            if (h != null && h.Alive && h.OwnerId == p.Id && !h.Id.ZoneGoverned)
            {
                var o = h.Id.Owner;
                Despawn(o);
            }
        }
    }

    private static void Grow(CView c, int n)
    {
        if (c.V.Length >= n)
            return;
        Array.Resize(ref c.V, n);
        Array.Resize(ref c.Hist, n);
        Array.Resize(ref c.HistTick, n);
        Array.Resize(ref c.Stamp, n);
    }

    // ── the tick ──

    private void HostTick(int tick, double now)
    {
        long t0 = Stopwatch.GetTimestamp();
        _buildTick = tick;
        _partBytes = Session.Config.MaxUnreliableSize - 4;
        // 1. capture the authority's states, the grid, the always-relevant list, owners
        _grid.Clear(_slotHigh);
        _alwaysCount = 0;
        foreach (var c in _clients)
        {
            c.OwnedCount = 0;
            Grow(c, _slots.Length);
        }
        for (int s = 0; s < _slotHigh; s++)
        {
            var h = _slots[s];
            if (h == null || !h.Alive)
                continue;
            if (!h.Remote)
            {
                CaptureStates(h.Id, h.Cur, now);
                h.Pos = h.Id.Owner.Transform.Position;
                h.CurTime = now;
                RecordHit(h.Id, h.Cur.AsSpan(0, h.W), now);   // [wyrdmark-netzones]
            }
            if (h.Always)
            {
                if (_alwaysCount == _always.Length)
                    Array.Resize(ref _always, _always.Length * 2);
                _always[_alwaysCount++] = s;
            }
            else
                _grid.Add(s, h.Pos);
            if (h.OwnerId >= 0 && _clientById.TryGetValue(h.OwnerId, out var oc))
            {
                if (oc.OwnedCount == oc.Owned.Length)
                    Array.Resize(ref oc.Owned, oc.Owned.Length * 2);
                oc.Owned[oc.OwnedCount++] = s;
            }
        }
        // 2. per client: focus, input ack, resend delay, budget
        HostHandoverTimers(now);   // [wyrdmark-netzones]
        ushort timeOffset = (ushort)Math.Clamp((now - tick / (double)TickRate) * 10000, 0, ushort.MaxValue);
        foreach (var c in _clients)
        {
            Vector3? f = FocusOf?.Invoke(c.Player) ?? OwnedFocus(c);   // [wyrdmark-netzones] not a zone creature it simulates
            c.Focus = f ?? Vector3.Zero;
            c.InputAck = InputAckFor?.Invoke(c.Player) ?? 0;
            c.TimeOffset = timeOffset;
            c.ResendTicks = Math.Max(2, (int)Math.Ceiling((c.Conn.RttSeconds * 1.5 + 0.05) * TickRate));
            // [wyrdmark-netzones] a budget per client this tick, minus what higher-priority streams already spent
            int budget = ClientBudget?.Invoke(c.Player) ?? BytesPerSecondPerClient;
            double perTick = budget / (double)TickRate;
            double credit = Math.Min(c.Credit + perTick, 2 * perTick);
            if (c.Debt > 0)
                credit = Math.Max(credit - c.Debt, Math.Min(credit, -2 * perTick));   // other streams' bytes; never starves it for long
            c.Credit = credit;
            c.Debt = 0;
            c.S.Budget = budget;
        }
        // 3. one job per client (JobSite: in parallel while it pays)
        int n = _clients.Count;
        _stamp++;
        if (n > 0)
        {
            switch (BuildMode)
            {
                case NetBuildMode.Serial:
                    _buildBody(0, n * 64);
                    LastBuildParallel = false;
                    break;
                case NetBuildMode.Parallel:
                    Jobs.For(n * 64, 64, _buildBody);
                    LastBuildParallel = n > 1 && Jobs.Workers > 0;
                    break;
                default:
                    _buildSite.For(n * 64, 64, _buildBody);
                    LastBuildParallel = _buildSite.LastParallel;
                    break;
            }
        }
        // 4. send (main thread)
        foreach (var c in _clients)
            SendBuilt(c, tick, now);
        HostFlushPendingInputs();   // [wyrdmark-netzones] inputs whose authority's spawn just went out
        // 5. slots of despawned objects are free once every view processed them
        foreach (int s in _pendingFree)
        {
            _slots[s] = null;
            _freeSlots.Push(s);
        }
        _pendingFree.Clear();
        LastBuildMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    // one chunk of 64 indices per client (JobSite runs the whole range at once when it runs serially)
    private void BuildChunk(int i0, int i1)
    {
        for (int k = i0 >> 6; k < (i1 + 63) >> 6; k++)
            BuildClient(_clients[k]);
    }
    private void CaptureChunk(int i0, int i1)
    {
    }

    private void Want(CView c, int s)
    {
        if (c.Stamp[s] == _stamp)
            return;
        c.Stamp[s] = _stamp;
        if (c.WantCount == c.Want.Length)
            Array.Resize(ref c.Want, c.Want.Length * 2);
        c.Want[c.WantCount++] = s;
    }

    private static float Dist2D(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X, dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Relevancy for one client: who should it see now; despawn and spawn entries for the differences.</summary>
    private void UpdateRelevancy(CView c, int tick)
    {
        c.WantCount = 0;
        int stamp = _stamp;
        for (int i = 0; i < _alwaysCount; i++)
            Want(c, _always[i]);
        for (int i = 0; i < c.OwnedCount; i++)
            Want(c, c.Owned[i]);
        float hyst = RelevancyHysteresis;
        int n = _grid.QueryInto(c.Focus, _maxRadius * hyst, ref c.Cand, c.Seen, ++c.SeenStamp);
        for (int k = 0; k < n; k++)
        {
            int s = c.Cand[k];
            var h = _slots[s];
            if (h == null || !h.Alive)
                continue;
            float lim = c.V[s].Rel ? h.Radius * hyst : h.Radius;
            if (Dist2D(h.Pos, c.Focus) <= lim && (Interest == null || Interest.IsRelevant(c.Player.Id, h.Pos)))
                Want(c, s);
        }
        // leaving
        for (int i = 0; i < c.RelCount; i++)
        {
            int s = c.Rel[i];
            if (c.Stamp[s] == stamp && c.V[s].NetId == _slots[s]!.NetId)
                continue;   // still relevant, same incarnation
            WriteDespawn(c, c.V[s].NetId);
            Release(c, s);
            c.V[s] = default;
        }
        // entering
        if (c.Rel.Length < c.WantCount)
            c.Rel = new int[Math.Max(c.WantCount, c.Rel.Length * 2)];
        c.RelCount = 0;
        for (int i = 0; i < c.WantCount; i++)
        {
            int s = c.Want[i];
            if (!c.V[s].Rel)
                WriteSpawn(c, s, tick);
            c.Rel[c.RelCount++] = s;
        }
        c.S.Relevant = c.RelCount;
    }

    private void Release(CView c, int s)
    {
        var h = c.Hist[s];
        if (h != null)
        {
            int w = h.Length / History;
            (c.Pool[w] ??= new Stack<uint[]>()).Push(h);
            c.Hist[s] = null;
        }
        var t = c.HistTick[s];
        if (t != null)
        {
            c.TickPool.Push(t);
            c.HistTick[s] = null;
        }
    }

    private void AppendSpawn(CView c, ReadOnlySpan<byte> entry)
    {
        if (c.SpawnLen + entry.Length > c.SpawnBuf.Length)
            Array.Resize(ref c.SpawnBuf, Math.Max(c.SpawnBuf.Length * 2, c.SpawnLen + entry.Length));
        entry.CopyTo(c.SpawnBuf.AsSpan(c.SpawnLen));
        c.SpawnLen += entry.Length;
        c.SpawnCount++;
    }

    private void WriteDespawn(CView c, uint netId)
    {
        Span<byte> b = stackalloc byte[12];
        var w = new NetWriter(b);
        w.WriteByte(0);
        w.WriteVarUInt(netId);
        AppendSpawn(c, w.WrittenSpan);
        c.S.Despawns++;
    }

    private void WriteSpawn(CView c, int s, int tick)
    {
        var h = _slots[s]!;
        int W = h.W;
        ref var v = ref c.V[s];
        // history: entry 0 = the spawn state, acknowledged by construction (the spawn is reliable)
        var pool = c.Pool[Math.Max(1, W)];
        var hist = pool != null && pool.Count > 0 ? pool.Pop() : new uint[History * Math.Max(1, W)];
        var ticks = c.TickPool.Count > 0 ? c.TickPool.Pop() : new int[History];
        c.Hist[s] = hist;
        c.HistTick[s] = ticks;
        h.Cur.AsSpan(0, W).CopyTo(hist);
        ticks[0] = tick;
        v = new View { Rel = true, NetId = h.NetId, SpawnTick = tick, AckedEntry = 0, AckedTick = tick, Head = 1, Count = 1, LastSentTick = -1, NackTick = int.MinValue };
        // the entry: tag, id, kind, owner, flags, words
        var body = new NetWriter(c.EntryScratch);
        NetDelta.Write(ref body, h.Cur.AsSpan(0, W), default, h.Layout);
        var bytes = body.WrittenSpan;
        Span<byte> head = stackalloc byte[200];
        var w = new NetWriter(head);
        w.WriteByte(1);
        w.WriteVarUInt(h.NetId);
        w.WriteString(h.Kind);
        w.WriteVarUInt((ulong)(h.OwnerId + 1));
        // [wyrdmark-netzones] a relayed object's spawn state carries its capture age too (flag 4 + 2 ms units)
        uint spawnLag = h.Remote ? (uint)Math.Clamp(Math.Round((tick / (double)TickRate - h.CurTime) * 500), 0, 255) : 0;
        w.WriteByte((byte)((h.Id.Authority == NetAuthority.Owner ? 1 : 0) | (h.Id.Predicted ? 2 : 0) | (spawnLag > 0 ? 4 : 0)));
        if (spawnLag > 0)
            w.WriteByte((byte)spawnLag);
        w.WriteVarUInt((ulong)W);
        w.WriteVarUInt((ulong)bytes.Length);
        AppendSpawn(c, w.WrittenSpan);
        c.SpawnCount--;   // one entry, appended in two pieces
        AppendSpawn(c, bytes);
        c.S.Spawns++;
    }

    private void BuildClient(CView c)
    {
        int tick = _buildTick;
        double partTime = tick / (double)TickRate + c.TimeOffset / 10000.0;   // [wyrdmark-netzones] what the client reads as the part's time
        c.SpawnLen = 0;
        c.SpawnCount = 0;
        c.PartCount = 0;
        UpdateRelevancy(c, tick);

        // candidates: relevant objects whose state differs from what the client has (or may have: in flight, recent)
        int cand = 0;
        for (int i = 0; i < c.RelCount; i++)
        {
            int s = c.Rel[i];
            var h = _slots[s]!;
            ref var v = ref c.V[s];
            if (h.Remote && h.OwnerId == c.Player.Id)
                continue;   // its owner is the authority
            if (h.OwnerId == c.Player.Id && h.Id.Authority == NetAuthority.Owner)
                continue;
            if (v.SpawnTick > c.SpawnAcked)
                continue;               // the client has not applied the spawn yet
            int W = h.W;
            var hist = c.Hist[s]!;
            ReadOnlySpan<uint> cur = h.Cur.AsSpan(0, W);
            bool hasBase = v.AckedEntry >= 0 && !v.NeedFull && !(v.Count == History && v.Head == v.AckedEntry);
            if (hasBase && cur.SequenceEqual(hist.AsSpan(v.AckedEntry * W, W)))
                continue;
            int newest = (v.Head + History - 1) % History;
            if (v.LastSentTick >= 0 && tick - v.LastSentTick < c.ResendTicks && newest != v.AckedEntry
                && cur.SequenceEqual(hist.AsSpan(newest * W, W)))
                continue;   // sent, waiting for its ack
            // [wyrdmark-netzones] update rate by distance: beyond RateDistance an object is sent every ceil(d / RateDistance) ticks
            if (RateDistance > 0 && v.LastSentTick >= 0 && !h.Always)
            {
                float dm = Dist2D(h.Pos, c.Focus);
                if (dm > RateDistance && tick - v.LastSentTick < Math.Min(MaxRateDivisor, (int)MathF.Ceiling(dm / RateDistance)))
                    continue;
            }
            float d = Dist2D(h.Pos, c.Focus) / Math.Max(1f, h.Radius);
            v.Acc += h.Weight / (1f + 4f * d * d);
            if (cand == c.Cand.Length)
            {
                Array.Resize(ref c.Cand, cand * 2);
                Array.Resize(ref c.Key, cand * 2);
            }
            if (c.Key.Length < c.Cand.Length)
                Array.Resize(ref c.Key, c.Cand.Length);
            c.Cand[cand] = s;
            c.Key[cand] = -v.Acc;
            cand++;
        }
        Array.Sort(c.Key, c.Cand, 0, cand);

        // selection within the budget (spawn bytes count against it)
        double avail = c.Credit - c.SpawnLen;
        int sel = 0;
        long bits = 0;
        for (int k = 0; k < cand; k++)
        {
            int s = c.Cand[k];
            var h = _slots[s]!;
            ref var v = ref c.V[s];
            int W = h.W;
            bool hasBase = v.AckedEntry >= 0 && !v.NeedFull && !(v.Count == History && v.Head == v.AckedEntry);
            var basis = hasBase ? (ReadOnlySpan<uint>)c.Hist[s]!.AsSpan(v.AckedEntry * W, W) : default;
            int age = hasBase ? tick - v.AckedTick : 0;
            if (hasBase && (age <= 0 || age > 4000))
            {
                hasBase = false;
                basis = default;
                age = 0;
            }
            int eb = 10 + 9 + NetDelta.BitVarSize((uint)age, 3) + NetDelta.SizeBits(h.Cur.AsSpan(0, W), basis, h.Layout);
            long nb = bits + eb;
            double bytes = nb / 8.0 + 12.0 * (1 + nb / 8 / Math.Max(1, _partBytes - 12));
            if (bytes > avail)
                break;
            bits = nb;
            if (sel == c.Sel.Length)
            {
                Array.Resize(ref c.Sel, sel * 2);
                Array.Resize(ref c.SelKey, sel * 2);
            }
            c.Sel[sel] = s * 32 + (hasBase ? v.AckedEntry + 1 : 0);
            c.SelKey[sel] = h.NetId;
            sel++;
        }
        c.S.Pending = cand - sel;
        Array.Sort(c.SelKey, c.Sel, 0, sel);   // by net id: ids delta-code into a few bits

        // parts
        int written = 0, partBytes = 0, full = 0;
        int idx = 0;
        while (idx < sel && c.PartCount < MaxPartsPerTick)
        {
            var buf = c.Parts[c.PartCount] ??= new byte[Math.Max(_partBytes, 256)];
            var w = new NetWriter(buf.AsSpan(0, _partBytes));
            ushort seq = c.NextPart++;
            w.WriteByte(0);
            w.WriteVarUInt((ulong)tick);
            w.WriteUInt16(seq);
            w.WriteUInt16(c.TimeOffset);
            w.WriteVarUInt(c.InputAck);
            int countPos = w.Position;
            w.WriteUInt16(0);
            ref var rec = ref c.Recs[seq & (PartRing - 1)];
            rec = new PartRec { Seq = seq, Used = true, Tick = tick, RefStart = c.RefHead };
            int count = 0;
            uint prev = 0;
            int limitBits = _partBytes * 8;
            for (; idx < sel; idx++)
            {
                int s = c.Sel[idx] >> 5, baseEntry = (c.Sel[idx] & 31) - 1;
                var h = _slots[s]!;
                ref var v = ref c.V[s];
                int W = h.W;
                var hist = c.Hist[s]!;
                var cur = h.Cur.AsSpan(0, W);
                var basis = baseEntry >= 0 ? (ReadOnlySpan<uint>)hist.AsSpan(baseEntry * W, W) : default;
                int age = baseEntry >= 0 ? tick - v.AckedTick : 0;
                uint dId = h.NetId - prev;
                // [wyrdmark-netzones] a relayed state (a client simulates the object) carries how long before the part's time its
                // authority captured it (2 ms units, ≤ 0.5 s): every peer then has the object's real timeline, through hand-overs
                uint lag = h.Remote ? (uint)Math.Clamp(Math.Round((partTime - h.CurTime) * 500), 0, 255) : 0;
                int eb = NetDelta.BitVarSize(dId, 4) + NetDelta.BitVarSize((uint)age, 3) + 1 + (lag > 0 ? 8 : 0) + NetDelta.SizeBits(cur, basis, h.Layout);
                if (w.BitLength + eb > limitBits)
                    break;
                NetDelta.WriteBitVar(ref w, dId, 4);
                NetDelta.WriteBitVar(ref w, (uint)age, 3);
                w.WriteBool(lag > 0);
                if (lag > 0)
                    w.WriteBits(lag, 8);
                NetDelta.Write(ref w, cur, basis, h.Layout);
                prev = h.NetId;
                // history entry for this send
                int e = v.Head;
                if (v.Count == History && e == v.AckedEntry)
                    v.AckedEntry = -1;
                cur.CopyTo(hist.AsSpan(e * W, W));
                c.HistTick[s]![e] = tick;
                v.Head = (byte)((e + 1) % History);
                if (v.Count < History)
                    v.Count++;
                v.LastSentTick = tick;
                v.Acc = 0;
                if (baseEntry < 0)
                    full++;
                long r = c.RefHead++ & (RefCap - 1);
                c.RefSlot[r] = s;
                c.RefEntry[r] = e;
                c.RefTick[r] = tick;
                c.RefNet[r] = h.NetId;
                count++;
            }
            if (count == 0)
            {
                c.NextPart--;
                rec.Used = false;
                break;
            }   // nothing fits (cannot happen: an entry fits a part)
            w.WriteUInt16At(countPos, (ushort)count);
            rec.RefCount = count;
            c.PartLen[c.PartCount] = w.WrittenSpan.Length;
            c.PartSeq[c.PartCount] = seq;
            partBytes += c.PartLen[c.PartCount];
            c.PartCount++;
            written += count;
        }
        c.Credit -= partBytes + c.SpawnLen;
        c.S.SentLastTick = written;
        c.S.SnapshotBytesLastTick = partBytes;
        c.S.ObjectsSent += written;
        c.S.FullSends += full;
        c.S.SnapshotBytes += partBytes;
        c.S.Credit = c.Credit;
        c.WinSnap += partBytes;
        c.WinSpawn += c.SpawnLen;
    }

    private void SendBuilt(CView c, int tick, double now)
    {
        if (c.SpawnCount > 0)
            SendSpawns(c, tick);
        for (int i = 0; i < c.PartCount; i++)
        {
            var body = c.Parts[i].AsSpan(0, c.PartLen[i]);
            if (c.Conn.TracksDelivery)
                Session.SendRawTracked(c.Player, SnapMsg, body, (uint)c.PartSeq[i] + 1);
            else
                Session.SendRaw(c.Player, SnapMsg, body);
        }
        if (double.IsNaN(c.WinStart))
            c.WinStart = now;
        else if (now - c.WinStart >= 1.0)
        {
            double dt = now - c.WinStart;
            c.S.SnapshotBytesPerSec = c.WinSnap / dt;
            c.S.SpawnBytesPerSec = c.WinSpawn / dt;
            c.WinSnap = 0;
            c.WinSpawn = 0;
            c.WinStart = now;
        }
    }

    private void SendSpawns(CView c, int tick)
    {
        var w = NetWriter.Rent(c.SpawnLen + 16);
        try
        {
            w.WriteVarUInt((ulong)tick);
            w.WriteVarUInt((ulong)c.SpawnCount);
            w.WriteRaw(c.SpawnBuf.AsSpan(0, c.SpawnLen));
            Session.SendRaw(c.Player, SpawnMsg, w.WrittenSpan);
        }
        finally { w.Dispose(); }
        c.SpawnLen = 0;
        c.SpawnCount = 0;
    }

    /// <summary>Host: writes the live set relevant to <paramref name="to"/> (spawn entries with full states) into a message of
    /// the game's own (its join state), and marks them spawned for that client. The client reads it with
    /// <see cref="ReadLiveSet"/>. The message must travel on <see cref="NetChannel.ReliableOrdered"/> (the replication's
    /// spawns follow it on that channel). Without it, the next tick spawns the live set by itself.</summary>
    public void WriteLiveSet(NetPlayer to, ref NetWriter w)
    {
        if (!Session.IsHost)
            throw new InvalidOperationException("net: the host writes the live set");
        if (to.Connection == null || !_clientByConn.TryGetValue(to.Connection, out var c))
        {
            w.WriteVarUInt(0);
            w.WriteVarUInt(0);
            return;
        }
        int tick = (int)Math.Max(_lastTick, 0);
        _buildTick = tick;
        _stamp++;
        foreach (var x in _clients)
            Grow(x, _slots.Length);
        _grid.Clear(_slotHigh);
        _alwaysCount = 0;
        c.OwnedCount = 0;
        for (int s = 0; s < _slotHigh; s++)
        {
            var h = _slots[s];
            if (h == null || !h.Alive)
                continue;
            if (!h.Remote)
            {
                CaptureStates(h.Id, h.Cur, Session.HostTime);
                h.Pos = h.Id.Owner.Transform.Position;
            }
            if (h.Always)
            {
                if (_alwaysCount == _always.Length)
                    Array.Resize(ref _always, _always.Length * 2);
                _always[_alwaysCount++] = s;
            }
            else
                _grid.Add(s, h.Pos);
            if (h.OwnerId == to.Id)
            {
                if (c.OwnedCount == c.Owned.Length)
                    Array.Resize(ref c.Owned, c.Owned.Length * 2);
                c.Owned[c.OwnedCount++] = s;
            }
        }
        Vector3? f = FocusOf?.Invoke(to) ?? OwnedFocus(c);
        c.Focus = f ?? Vector3.Zero;
        c.SpawnLen = 0;
        c.SpawnCount = 0;
        UpdateRelevancy(c, tick);
        w.WriteVarUInt((ulong)tick);
        w.WriteVarUInt((ulong)c.SpawnCount);
        w.WriteRaw(c.SpawnBuf.AsSpan(0, c.SpawnLen));
        c.WinSpawn += c.SpawnLen;
        c.SpawnLen = 0;
        c.SpawnCount = 0;
    }

    // ── acks, nacks ──

    private void HostPartDelivered(NetConnection conn, uint token)
    {
        if (token == 0 || !_clientByConn.TryGetValue(conn, out var c))
            return;
        PartAcked(c, (ushort)(token - 1));
    }

    private void PartAcked(CView c, ushort seq)
    {
        ref var rec = ref c.Recs[seq & (PartRing - 1)];
        if (!rec.Used || rec.Seq != seq || rec.Acked)
            return;
        rec.Acked = true;
        if (c.RefHead - rec.RefStart > RefCap)
            return;
        for (int k = 0; k < rec.RefCount; k++)
        {
            long r = (rec.RefStart + k) & (RefCap - 1);
            int s = c.RefSlot[r], e = c.RefEntry[r], t = c.RefTick[r];
            if ((uint)s >= (uint)c.V.Length)
                continue;
            ref var v = ref c.V[s];
            if (!v.Rel || v.NetId != c.RefNet[r])
                continue;
            var ticks = c.HistTick[s];
            if (ticks == null || ticks[e] != t)
                continue;               // overwritten since
            if (v.NeedFull)
            {
                if (t <= v.NackTick)
                    continue;
                v.NeedFull = false;
            }
            if (v.AckedEntry >= 0 && t <= v.AckedTick)
                continue;
            v.AckedEntry = (sbyte)e;
            v.AckedTick = t;
        }
    }

    private void OnAckMsg(NetPlayer from, ref NetReader r)
    {
        if (!Session.IsHost || from.Connection == null || !_clientByConn.TryGetValue(from.Connection, out var c))
            return;
        int spawnTick = (int)r.ReadVarUInt() - 1;
        byte hasParts = r.ReadByte();
        if (r.Failed)
            return;
        if (spawnTick > c.SpawnAcked)
            c.SpawnAcked = spawnTick;
        if (hasParts == 0)
            return;
        ushort latest = r.ReadUInt16();
        ulong bits = r.ReadUInt64();
        if (r.Failed)
            return;
        PartAcked(c, latest);
        for (int i = 0; i < 64; i++)
        if ((bits & (1UL << i)) != 0)
            PartAcked(c, (ushort)(latest - 1 - i));
    }

    private void OnNackMsg(NetPlayer from, ref NetReader r)
    {
        if (!Session.IsHost || from.Connection == null || !_clientByConn.TryGetValue(from.Connection, out var c))
            return;
        int n = r.ReadVarCount(4096);
        for (int i = 0; i < n && !r.Failed; i++)
        {
            uint id = (uint)r.ReadVarUInt();
            if (_slotByNetId.TryGetValue(id, out int s) && s < c.V.Length)
                NeedFull(c, s, id);
        }
        int parts = r.ReadVarCount(4096);
        for (int i = 0; i < parts && !r.Failed; i++)
        {
            ushort seq = r.ReadUInt16();
            ref var rec = ref c.Recs[seq & (PartRing - 1)];
            if (!rec.Used || rec.Seq != seq || c.RefHead - rec.RefStart > RefCap)
                continue;
            for (int k = 0; k < rec.RefCount; k++)
            {
                long rr = (rec.RefStart + k) & (RefCap - 1);
                NeedFull(c, c.RefSlot[rr], c.RefNet[rr]);
            }
        }
    }

    private void NeedFull(CView c, int s, uint netId)
    {
        if ((uint)s >= (uint)c.V.Length)
            return;
        ref var v = ref c.V[s];
        if (!v.Rel || v.NetId != netId)
            return;
        v.NeedFull = true;
        v.NackTick = (int)Math.Max(_lastTick, 0);
        v.AckedEntry = -1;
        c.S.Nacks++;
    }

    // ── owned objects ──

    private void OnOwnedMsg(NetPlayer from, ref NetReader r)
    {
        if (!Session.IsHost)
            return;
        int tick = (int)r.ReadVarUInt();
        double offset = r.ReadUInt16() / 10000.0;
        int n = r.ReadVarCount(MaxWords);
        double now = Session.HostTime;
        double t = Math.Clamp(tick / (double)TickRate + offset, now - 1.0, now + 0.25);
        for (int i = 0; i < n && !r.Failed; i++)
        {
            uint id = (uint)r.ReadVarUInt();
            if (!_slotByNetId.TryGetValue(id, out int s))
                return;   // unknown: the rest cannot be parsed
            var h = _slots[s]!;
            var words = _scratch.AsSpan(0, h.W);
            NetDelta.Read(ref r, words, default, h.Layout);
            if (r.Failed)
                return;
            if (h.OwnerId != from.Id || h.Id.Authority != NetAuthority.Owner || !h.Remote || h.HandingOver)
                continue;
            if (tick <= h.OwnedTick)
                continue;   // [wyrdmark-netzones] parts go unreliable: an older state of this object
            double dt = double.IsNaN(h.LastOwned) ? 1.0 / TickRate : Math.Max(1e-3, now - h.LastOwned);
            bool ok = true;
            if (ValidateOwned != null)
            {
                var u = new NetOwnedUpdate(h.Id, from, words, h.Cur.AsSpan(0, h.W), dt);
                try
                {
                    ok = ValidateOwned(in u);
                }
                catch (Exception e) { ok = false; Console.Error.WriteLine("[net] ValidateOwned threw: " + e.Message); }
            }
            if (!ok)
            {
                Vetoed?.Invoke(h.Id, from);
                if (now - h.LastCorrection >= 0.25)
                {
                    h.LastCorrection = now;
                    SendCorrection(from, h);
                }
                continue;
            }
            words.CopyTo(h.Cur);
            h.LastOwned = now;
            h.OwnedTick = tick;
            h.CurTime = t;
            var ts = h.Id.TransformStateRef;
            h.Pos = ts != null ? ts.DecodePosition(words.Slice(h.Id.OffsetOf(ts), ts.Layout.Count)) : h.Pos;
            ApplyStates(h.Id, words, t, snap: false);
            RecordHit(h.Id, words, t);   // [wyrdmark-netzones]
        }
    }

    private void SendCorrection(NetPlayer to, HObj h)
    {
        var w = NetWriter.Rent(64 + h.W * 4);
        try
        {
            w.WriteVarUInt(h.NetId);
            w.WriteVarUInt((ulong)Math.Max(_lastTick, 0));
            NetDelta.Write(ref w, h.Cur.AsSpan(0, h.W), default, h.Layout);
            Session.SendRaw(to, CorrectMsg, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    private void HostPresent(double renderTime)
    {
        for (int i = 0; i < _remoteSlots.Count; i++)
        {
            var h = _slots[_remoteSlots[i]];
            if (h == null || !h.Alive)
                continue;
            foreach (var st in h.Id.StatesArr)
            if (st is INetPresented p)
                p.Present(renderTime);
        }
    }

    /// <summary>[wyrdmark-netzones] The default focus of a client: its first owned object that is not zone-governed (its avatar,
    /// not a creature of a zone it simulates).</summary>
    private Vector3? OwnedFocus(CView c)
    {
        for (int i = 0; i < c.OwnedCount; i++)
        {
            var h = _slots[c.Owned[i]];
            if (h != null && h.Alive && !h.Id.ZoneGoverned)
                return h.Pos;
        }
        return null;
    }

    /// <summary>[wyrdmark-netzones] Host: a client's focus as the replication computes it (<see cref="FocusOf"/>, else its first
    /// owned object that is not zone-governed); null when it has none.</summary>
    public Vector3? FocusDefault(NetPlayer player)
    {
        if (FocusOf?.Invoke(player) is { } f)
            return f;
        if (player.Connection == null || !_clientByConn.TryGetValue(player.Connection, out var c))
            return null;
        return OwnedFocus(c);   // (the owned list of the last tick)
    }

    /// <summary>[wyrdmark-netzones] Host: <paramref name="bytes"/> another stream (records, resyncs, inputs) sent to
    /// <paramref name="player"/>: its next snapshots get that much less (one budget per client, priorities by stream).</summary>
    public void ChargeBandwidth(NetPlayer player, int bytes)
    {
        if (player.Connection != null && _clientByConn.TryGetValue(player.Connection, out var c))
            c.Debt += bytes;
    }

    /// <summary>[wyrdmark-netzones] Host: the snapshot credit a client has left after the last tick (bytes; negative = in debt).</summary>
    public double CreditOf(NetPlayer player) => player.Connection != null && _clientByConn.TryGetValue(player.Connection, out var c) ? c.Credit : 0;

    /// <summary>Host: is this object spawned on that client (relevant to it)?</summary>
    public bool IsRelevantTo(NetIdentity id, NetPlayer player)
        => Session.IsHost && id.Slot >= 0 && player.Connection != null && _clientByConn.TryGetValue(player.Connection, out var c)
           && id.Slot < c.V.Length && c.V[id.Slot].Rel;
}
