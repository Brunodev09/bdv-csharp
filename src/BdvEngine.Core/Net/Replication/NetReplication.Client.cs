// [net] NetReplication, client side: spawns from the host (kind factories), snapshot decoding against the received-state
// rings, interpolation, owned objects (state to the host, corrections), prediction (reconcile), acks and nacks.
using System.Numerics;   // [wyrdmark-netzones]
namespace BdvEngine.Net;

public sealed partial class NetReplication
{
    private sealed class CObj
    {
        public NetIdentity Id = null!;
        public uint NetId;
        public NetLayout Layout = null!;
        public int W;
        public NetKind Kind = null!;
        public uint[] Hist = null!;
        public int[] HistTick = null!;
        public int Head, Count, Newest = int.MinValue, ListIndex;
        public bool OwnedHere, Predicted;
        public INetPresented[] Presented = Array.Empty<INetPresented>();
        public uint[]? LastSent;          // [wyrdmark-netzones] owned: the words last sent to the host
        public uint[]? Now;               //   … and the words captured this tick
        public double LastSentTime = double.NegativeInfinity;
    }

    private readonly Dictionary<uint, CObj> _cobjs = new();
    private readonly List<CObj> _cList = new();
    private readonly (uint Id, NetLayout? Layout)[] _gone = new (uint, NetLayout?)[256];
    private int _goneNext;
    private int _spawnTickApplied = -1, _spawnTickSent = -2;
    private int _spawnAckRepeats;   // [wyrdmark-netzones]
    private ushort _partLatest;
    private ulong _partBits;
    private bool _hasPart, _partsDirty;
    private readonly List<uint> _nackIds = new();
    private readonly List<ushort> _nackParts = new();
    private int _ownedCount;
    private double _lastAckSent = double.NegativeInfinity;
    private readonly HashSet<string> _warned = new();

    /// <summary>Client: snapshot parts received, entries applied, entries that needed a missing baseline (nacked).</summary>
    public long PartsReceived
    {
        get; private set;
    }
    public long EntriesApplied
    {
        get; private set;
    }
    public long NacksSent
    {
        get; private set;
    }
    public long SnapshotBytesReceived
    {
        get; private set;
    }
    /// <summary>Client: the replicated objects here (spawned by the host).</summary>
    public IEnumerable<NetIdentity> ClientObjects
    {
        get
        {
            foreach (var o in _cList)
                yield return o.Id;
        }
    }

    /// <summary>Client: an object's received-state ring, as text (tools).</summary>
    public string DescribeObject(uint netId)
    {
        if (!_cobjs.TryGetValue(netId, out var o))
            return "unknown";
        var ticks = string.Join(",", Enumerable.Range(0, o.Count).Select(k => o.HistTick[(o.Head - 1 - k + History) % History]));
        var t = o.Id.TransformStateRef;
        return $"newest {o.Newest} ring [{ticks}] owned {o.OwnedHere} predicted {o.Predicted}" + (t != null ? $" buffered {t.Buffered} newestT {t.NewestTime:F3} newestP {t.NewestPosition} pos {o.Id.Owner.Transform.Position}" : "");
    }

    private void Warn(string key, string text)
    {
        if (_warned.Add(key))
            Console.Error.WriteLine("[net] replication: " + text);
    }

    // ── spawns ──

    private void OnSpawnMsg(NetPlayer from, ref NetReader r)
    {
        if (!Session.IsClient)
            return;
        ReadSpawns(ref r);
    }

    /// <summary>Client: reads a live set the host wrote with <see cref="WriteLiveSet"/> into a message of the game.</summary>
    public void ReadLiveSet(ref NetReader r) => ReadSpawns(ref r);

    private void ReadSpawns(ref NetReader r)
    {
        int tick = (int)r.ReadVarUInt();
        int count = r.ReadVarCount(1 << 22);
        for (int i = 0; i < count && !r.Failed; i++)
        {
            byte tag = r.ReadByte();
            if (tag == 0)
            {
                uint id = (uint)r.ReadVarUInt();
                if (!r.Failed)
                    ClientDespawn(id);
                continue;
            }
            if (tag != 1)
            {
                r.Fail();
                break;
            }
            uint netId = (uint)r.ReadVarUInt();
            string? kind = r.ReadString(_strings, 128);
            int owner = (int)r.ReadVarUInt() - 1;
            byte flags = r.ReadByte();
            int spawnLag = (flags & 4) != 0 ? r.ReadByte() : 0;   // [wyrdmark-netzones]
            int w = r.ReadVarCount(MaxWords);
            var bytes = r.ReadBytes(MaxWords * 4 + 8);
            if (r.Failed || kind == null)
                break;
            ClientSpawn(netId, kind, owner, flags, w, bytes, tick, spawnLag);
        }
        if (!r.Failed && tick > _spawnTickApplied)
            _spawnTickApplied = tick;
    }

    private void ClientSpawn(uint netId, string key, int owner, byte flags, int w, ReadOnlySpan<byte> bytes, int tick, int spawnLag = 0)
    {
        if (_cobjs.ContainsKey(netId))
            return;
        var kind = FindKind(key);
        if (kind == null)
        {
            Warn("kind:" + key, $"no kind '{key}' registered here (RegisterKind): object #{netId} skipped");
            return;
        }
        var auth = (flags & 1) != 0 ? NetAuthority.Owner : NetAuthority.Host;
        bool mine = owner >= 0 && Session.LocalPlayer?.Id == owner;
        var info = new NetSpawnInfo { NetId = netId, Kind = key, OwnerPlayerId = owner, IsLocallyOwned = mine, Authority = auth };
        SimObject obj;
        try
        {
            obj = kind.Factory(in info);
        }
        catch (Exception e) { Warn("factory:" + key, $"the factory of '{key}' threw: {e.Message}"); return; }
        var id = obj.GetComponent<NetIdentity>();
        if (id == null)
        {
            id = new NetIdentity();
            obj.AddComponent(id);
        }
        id.NetId = netId;
        id.Kind = key;
        id.OwnerPlayerId = owner;
        id.Authority = auth;
        id.Predicted = (flags & 2) != 0;
        if (kind.ZoneGoverned)
            id.ZoneGoverned = true;   // [wyrdmark-netzones] (rates, ReleaseAuthorities, the client's own focus)
        id.CollectStates();
        if (id.LayoutAll.Count != w)
        {
            Warn("layout:" + key, $"'{key}' has {id.LayoutAll.Count} state words here, the host sent {w}: the factory must build the same states");
            DefaultDespawn(obj);
            return;
        }
        var words = _scratch.AsSpan(0, w);
        var br = new NetReader(bytes);
        NetDelta.Read(ref br, words, default, id.LayoutAll);
        if (br.Failed)
        {
            Warn("spawn:" + key, $"a spawn of '{key}' did not parse");
            DefaultDespawn(obj);
            return;
        }
        id.Replication = this;
        var o = new CObj
        {
            Id = id,
            NetId = netId,
            Layout = id.LayoutAll,
            W = w,
            Kind = kind,
            Hist = new uint[History * Math.Max(1, w)],
            HistTick = new int[History],
            OwnedHere = mine && auth == NetAuthority.Owner,
            Predicted = mine && auth == NetAuthority.Host && id.Predicted,
        };
        words.CopyTo(o.Hist);
        o.HistTick[0] = tick;
        o.Head = 1;
        o.Count = 1;
        o.Newest = tick;
        var pres = new List<INetPresented>();
        foreach (var st in id.StatesArr)
        if (st is INetPresented p)
            pres.Add(p);
        o.Presented = pres.ToArray();
        SetupStates(id, authorityHere: o.OwnedHere || o.Predicted);
        double spawnT = tick / (double)TickRate - spawnLag / 500.0;   // [wyrdmark-netzones] the state's capture time
        ApplyStates(id, words, spawnT, snap: true);
        if (obj.Parent == null && SpawnRoot != null)
            SpawnRoot.AddChild(obj);
        _cobjs[netId] = o;
        o.ListIndex = _cList.Count;
        _cList.Add(o);
        if (o.OwnedHere)
            _ownedCount++;
        TrackHit(id, kind);                         // [wyrdmark-netzones]
        RecordHit(id, words, spawnT);
        Spawned?.Invoke(id);
        ApplyEarlyGrant(o);                         // [wyrdmark-netzones] a grant that came before its spawn
    }

    private void ClientDespawn(uint netId)
    {
        if (!_cobjs.Remove(netId, out var o))
            return;
        int last = _cList.Count - 1;
        if (o.ListIndex != last)
        {
            _cList[o.ListIndex] = _cList[last];
            _cList[o.ListIndex].ListIndex = o.ListIndex;
        }
        _cList.RemoveAt(last);
        if (o.OwnedHere)
            _ownedCount--;
        _gone[_goneNext] = (netId, o.Layout);
        _goneNext = (_goneNext + 1) % _gone.Length;
        Despawned?.Invoke(o.Id);
        HitHistory?.Untrack(netId);                 // [wyrdmark-netzones]
        if (o.Id.TransformStateRef is { } dts)
            _smoothing.Remove(dts);
        _earlyGrants.Remove(netId);
        o.Id.Replication = null;
        var obj = o.Id.Owner;
        try
        {
            if (o.Kind.Despawn != null)
                o.Kind.Despawn(obj);
            else
                DefaultDespawn(obj);
        }
        catch (Exception e) { Warn("despawn:" + o.Kind.Key, $"despawning '{o.Kind.Key}' threw: {e.Message}"); }
    }

    private NetLayout? GoneLayout(uint netId)
    {
        foreach (var g in _gone)
        if (g.Id == netId && g.Layout != null)
            return g.Layout;
        return null;
    }

    private void ClientClear()
    {
        for (int i = _cList.Count - 1; i >= 0; i--)
            ClientDespawn(_cList[i].NetId);
        _spawnTickApplied = -1;
        _spawnTickSent = -2;
        _hasPart = false;
        _lastTick = long.MinValue;
        _earlyGrants.Clear();
        _smoothing.Clear();
        _renderClock = double.NaN;   // [wyrdmark-netzones]
    }

    // ── snapshots ──

    private void OnSnapMsg(NetPlayer from, ref NetReader r)
    {
        if (!Session.IsClient)
            return;
        SnapshotBytesReceived += r.Length;
        r.ReadByte();
        int tick = (int)r.ReadVarUInt();
        ushort seq = r.ReadUInt16();
        double offset = r.ReadUInt16() / 10000.0;
        uint inputAck = (uint)r.ReadVarUInt();
        int count = r.ReadUInt16();
        if (r.Failed)
            return;
        PartsReceived++;
        NotePart(seq);
        if (inputAck > LastInputAck)
        {
            LastInputAck = inputAck;
            InputAcked?.Invoke(inputAck);
        }
        double t = tick / (double)TickRate + offset;   // the host's capture time
        uint prev = 0;
        for (int i = 0; i < count; i++)
        {
            uint id = prev + NetDelta.ReadBitVar(ref r, 4);
            prev = id;
            uint age = NetDelta.ReadBitVar(ref r, 3);
            double et = r.ReadBool() ? t - r.ReadBits(8) / 500.0 : t;   // [wyrdmark-netzones] the authority's capture time
            if (r.Failed)
                return;
            if (!_cobjs.TryGetValue(id, out var o))
            {
                var gl = GoneLayout(id);
                if (gl == null)
                {
                    if (!_nackParts.Contains(seq))
                        _nackParts.Add(seq);
                    return;
                }   // cannot parse the rest
                NetDelta.Skip(ref r, age != 0, gl);
                continue;
            }
            var dest = _scratch.AsSpan(0, o.W);
            if (age == 0)
                NetDelta.Read(ref r, dest, default, o.Layout);
            else
            {
                int e = FindEntry(o, tick - (int)age);
                if (e < 0)
                {
                    NetDelta.Skip(ref r, true, o.Layout);
                    Nack(id);
                    continue;
                }
                NetDelta.Read(ref r, dest, o.Hist.AsSpan(e * o.W, o.W), o.Layout);
            }
            if (r.Failed)
                return;
            if (o.OwnedHere || tick <= o.Newest)
                continue;
            dest.CopyTo(o.Hist.AsSpan(o.Head * o.W, o.W));
            o.HistTick[o.Head] = tick;
            o.Head = (o.Head + 1) % History;
            if (o.Count < History)
                o.Count++;
            o.Newest = tick;
            EntriesApplied++;
            if (o.Predicted)
                Reconcile?.Invoke(o.Id, dest, inputAck);
            else
                ApplyStates(o.Id, dest, et, snap: false);
            RecordHit(o.Id, dest, et);   // [wyrdmark-netzones]
        }
    }

    private static int FindEntry(CObj o, int tick)
    {
        for (int k = 0; k < o.Count; k++)
        {
            int e = (o.Head - 1 - k + History) % History;
            if (o.HistTick[e] == tick)
                return e;
        }
        return -1;
    }

    private void Nack(uint id)
    {
        if (!_nackIds.Contains(id))
            _nackIds.Add(id);
    }

    private void NotePart(ushort seq)
    {
        _partsDirty = true;
        if (!_hasPart)
        {
            _hasPart = true;
            _partLatest = seq;
            _partBits = 0;
            return;
        }
        int d = (short)(seq - _partLatest);
        if (d > 0)
        {
            _partBits = d > 64 ? 0 : d == 64 ? 1UL << 63 : (_partBits << d) | (1UL << (d - 1));
            _partLatest = seq;
        }
        else if (d < 0 && -d <= 64)
            _partBits |= 1UL << (-d - 1);
    }

    private void OnCorrectMsg(NetPlayer from, ref NetReader r)
    {
        if (!Session.IsClient)
            return;
        uint id = (uint)r.ReadVarUInt();
        int tick = (int)r.ReadVarUInt();
        if (r.Failed || !_cobjs.TryGetValue(id, out var o))
            return;
        var words = _scratch.AsSpan(0, o.W);
        NetDelta.Read(ref r, words, default, o.Layout);
        if (r.Failed)
            return;
        ApplyStates(o.Id, words, tick / (double)TickRate, snap: true);   // the owner's transform applies corrections directly
        Corrected?.Invoke(o.Id);
    }

    // ── the client tick: owned states, acks, nacks ──

    private void ClientTick(int tick, double now)
    {
        var host = Session.HostPlayer;
        var hc = Session.HostConnection;
        if (host == null || hc == null)
            return;
        if (_ownedCount > 0)
            SendOwned(host, tick, now);
        bool explicitParts = !hc.TracksDelivery && _hasPart;
        // [wyrdmark-netzones] a spawn acknowledgement goes 3 ticks in a row (it is unreliable, and the host sends nothing about
        // the new objects until it has it: one lost ack used to leave them unrefreshed for up to the 1 s re-ack)
        if (_spawnTickApplied != _spawnTickSent)
            _spawnAckRepeats = 3;
        if (_spawnAckRepeats > 0 || (explicitParts && _partsDirty) || now - _lastAckSent >= 1.0)
        {
            if (_spawnAckRepeats > 0)
                _spawnAckRepeats--;
            Span<byte> b = stackalloc byte[32];
            var w = new NetWriter(b);
            w.WriteVarUInt((ulong)(_spawnTickApplied + 1));
            w.WriteByte(explicitParts ? (byte)1 : (byte)0);
            if (explicitParts)
            {
                w.WriteUInt16(_partLatest);
                w.WriteUInt64(_partBits);
            }
            Session.SendRaw(host, AckMsg, w.WrittenSpan);
            _spawnTickSent = _spawnTickApplied;
            _partsDirty = false;
            _lastAckSent = now;
        }
        if (_nackIds.Count > 0 || _nackParts.Count > 0)
        {
            var w = NetWriter.Rent(16 + _nackIds.Count * 5 + _nackParts.Count * 2);
            try
            {
                w.WriteVarUInt((ulong)_nackIds.Count);
                foreach (var id in _nackIds)
                    w.WriteVarUInt(id);
                w.WriteVarUInt((ulong)_nackParts.Count);
                foreach (var s in _nackParts)
                    w.WriteUInt16(s);
                Session.SendRaw(host, NackMsg, w.WrittenSpan);
            }
            finally { w.Dispose(); }
            NacksSent += _nackIds.Count + _nackParts.Count;
            _nackIds.Clear();
            _nackParts.Clear();
        }
    }

    // [wyrdmark-netzones] Owned objects (an avatar, or every creature of the zones this client simulates): the changed ones (and
    // the unchanged ones every OwnedRefresh, to repair loss) in packet-sized parts on the unreliable channel — each part stands
    // alone (the host drops a state older than one it has per object), so a client can own hundreds of objects — within
    // OwnedBytesPerSecond, the stalest first when they do not all fit.
    private readonly List<CObj> _ownedSend = new();
    private readonly Comparison<CObj> _byStale = static (a, b) => a.LastSentTime.CompareTo(b.LastSentTime);
    private double _ownedCredit;

    private void SendOwned(NetPlayer host, int tick, double now)
    {
        double perTick = OwnedBytesPerSecond / (double)TickRate;
        _ownedCredit = Math.Min(_ownedCredit + perTick, 2 * perTick);
        _ownedSend.Clear();
        // [wyrdmark-netzones] where this client's own avatar is (its first owned object that is not zone-governed)
        Vector3 me = default;
        bool haveMe = false;
        if (OwnedRateDistance > 0)
            for (int i = 0; i < _cList.Count && !haveMe; i++)
            {
                var o = _cList[i];
                if (o.OwnedHere && !o.Id.ZoneGoverned)
                {
                    me = o.Id.Owner.Transform.Position;
                    haveMe = true;
                }
            }
        for (int i = 0; i < _cList.Count; i++)
        {
            var o = _cList[i];
            if (!o.OwnedHere)
                continue;
            o.LastSent ??= new uint[Math.Max(1, o.W)];
            o.Now ??= new uint[Math.Max(1, o.W)];
            var words = o.Now.AsSpan(0, o.W);
            CaptureStates(o.Id, words, now);
            RecordHit(o.Id, words, now);
            bool changed = !words.SequenceEqual(o.LastSent.AsSpan(0, o.W));
            if (changed && GovernedOwnedRate > 0 && o.Id.ZoneGoverned)   // [wyrdmark-netzones] creature rate, lower far from the player
            {
                double interval = 1.0 / GovernedOwnedRate;
                if (haveMe)
                {
                    var op = o.Id.Owner.Transform.Position;
                    float dx = op.X - me.X, dz = op.Z - me.Z, d = MathF.Sqrt(dx * dx + dz * dz);
                    if (d > OwnedRateDistance)
                        interval *= Math.Min(4, MathF.Ceiling(d / OwnedRateDistance));
                }
                if (now - o.LastSentTime < interval - 1e-6)
                    continue;
            }
            if (changed || now - o.LastSentTime >= OwnedRefresh)
                _ownedSend.Add(o);
        }
        if (_ownedSend.Count == 0)
            return;
        if (_ownedSend.Count > 1)
            _ownedSend.Sort(_byStale);
        int partMax = Session.Config.MaxUnreliableSize - 8;
        ushort off = (ushort)Math.Clamp((now - tick / (double)TickRate) * 10000, 0, ushort.MaxValue);
        int idx = 0;
        Span<byte> part = stackalloc byte[Math.Max(256, partMax)];
        while (idx < _ownedSend.Count && _ownedCredit > 0)
        {
            var w = new NetWriter(part[..partMax]);
            w.WriteVarUInt((ulong)tick);
            w.WriteUInt16(off);
            int countPos = w.Position;
            w.WriteByte(0);   // count (≤ 64: one varint byte), patched below
            int n = 0;
            for (; idx < _ownedSend.Count && n < MaxWords; idx++)   // the host reads ≤ MaxWords entries per part
            {
                var o = _ownedSend[idx];
                var cur = o.Now!.AsSpan(0, o.W);
                int need = (NetDelta.SizeBits(cur, default, o.Layout) + 7) / 8 + 6;
                if (w.Length + need > partMax)
                    break;
                w.WriteVarUInt(o.NetId);
                NetDelta.Write(ref w, cur, default, o.Layout);
                cur.CopyTo(o.LastSent!);
                o.LastSentTime = now;
                n++;
            }
            if (n == 0)
                break;
            var bytes = w.WrittenSpan;
            part[countPos] = (byte)n;
            Session.SendRaw(host, OwnedMsg, part[..bytes.Length], NetChannel.Unreliable);
            _ownedCredit -= bytes.Length + 4;
        }
    }

    private void ClientPresent(double renderTime)
    {
        for (int i = 0; i < _cList.Count; i++)
        {
            var o = _cList[i];
            if (o.OwnedHere || o.Predicted)
                continue;
            var p = o.Presented;
            for (int k = 0; k < p.Length; k++)
                p[k].Present(renderTime);
        }
    }

    /// <summary>Client: objects whose transform ran past its newest state at the last present (late states).</summary>
    public int CountExtrapolating()
    {
        int n = 0;
        foreach (var o in _cList)
        if (o.Id.TransformStateRef is { Extrapolating: true })
            n++;
        return n;
    }
}
