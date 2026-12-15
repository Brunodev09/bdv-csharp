// [wyrdmark-netzones] Zone authority for open worlds: the world is cut into square zones (64 m for WYRDMARK); the host gives
// each zone a simulating peer — the nearest client that has the zone (subscribed + its records synced), sticky with a margin
// and a delay so owners do not flap, else the host — and moves every zone-governed object (creatures) to its zone's owner
// with NetReplication.TransferAuthority (no respawn, no pop). Interest = the zones each client subscribed, which a client ties
// to its WorldStreamer (CreateInterestLayer). Doc: docs/native/netzones.md §1–§3.
using System.Numerics;
using BdvEngine.Streaming;

namespace BdvEngine.Net;

/// <summary>[wyrdmark-netzones] A zone's owner changed (host and clients): −1 = the host.</summary>
public readonly record struct NetZoneOwnerChange(int Zx, int Zz, int OldOwner, int NewOwner);

/// <summary>
/// [wyrdmark-netzones] Zone ownership + zone interest on top of a <see cref="NetReplication"/>.
/// <code>
/// NetReplication.RegisterMessages(reg); NetZones.RegisterMessages(reg); NetRecords.RegisterMessages(reg);   // every peer
/// var repl = new NetReplication(session) { … };
/// var zones = new NetZones(repl, zoneSize: 64) { OwnRadius = 96 };
/// repl.RegisterKind("boar", MakeBoar, radius: 160, zoneGoverned: true …)     // zone creatures: NetKind.ZoneGoverned
/// // client: interest = the zones its streamer holds (records resync, entity relevancy, ownership candidates)
/// streamer.Add(zones.CreateInterestLayer(radius: 192));
/// // anywhere: who simulates this spot?
/// if (zones.IsAuthority(spawnPoint)) RunSpawner();
/// repl.AuthorityChanged += (id, mine) => creatureAi.SetActive(id, mine);
/// </code>
/// <para>Host each <see cref="EvaluateInterval"/>: for every zone some client subscribed, the eligible clients are those
/// within <see cref="OwnRadius"/> of its centre that have it (and its records, see <see cref="CanOwn"/>); the nearest wins;
/// the current owner keeps it within <c>OwnRadius × (1 + OwnHysteresis)</c> until a challenger is nearer by
/// <see cref="HandoverMargin"/> for <see cref="HandoverDelay"/>. No eligible client: the host. Then every zone-governed object
/// is placed in its zone (it changes zone only <see cref="BorderMargin"/> past the border) and handed to that zone's owner.</para>
/// <para>Threading: main thread (session handlers and <see cref="Update"/>); <see cref="IsRelevant"/> is read by the snapshot jobs.</para>
/// </summary>
public sealed class NetZones : INetInterest, IDisposable
{
    public const ushort ZonesMsg = NetMessageRegistry.EngineIdBase + 7;
    private const byte ZOwners = 0, ZSub = 1, ZUnsub = 2, ZRefused = 3;

    /// <summary>Registers the zone messages (every peer, before the session starts).</summary>
    public static void RegisterMessages(NetMessageRegistry reg)
    {
        if (reg.Find(ZonesMsg) != null)
            return;
        reg.RegisterRaw(ZonesMsg, "zones", NetChannel.ReliableOrdered);
    }

    public NetReplication Replication
    {
        get;
    }
    public NetSession Session
    {
        get;
    }
    public float ZoneSize
    {
        get;
    }

    /// <summary>Host: a client within this distance (its focus ↔ the zone centre, m) may own the zone.</summary>
    public float OwnRadius { get; set; } = 96f;
    /// <summary>Host: the owner keeps the zone out to OwnRadius × (1 + this).</summary>
    public float OwnHysteresis { get; set; } = 0.25f;
    /// <summary>Host: a challenger must be this much nearer than the owner (m) …</summary>
    public float HandoverMargin { get; set; } = 24f;
    /// <summary>… for this long (s) before the zone changes hands.</summary>
    public double HandoverDelay { get; set; } = 1.5;
    /// <summary>Host: an object leaves its zone only this far past the border (m): no ping-pong along a border.</summary>
    public float BorderMargin { get; set; } = 3f;
    /// <summary>Host: seconds between ownership passes.</summary>
    public double EvaluateInterval { get; set; } = 0.25;
    /// <summary>Host: most zones one client may subscribe; subscriptions farther than twice <see cref="MaxInterestRadius"/> from
    /// its focus are refused and the client is told (a client cannot ask for the whole world; the factor two leaves room for a
    /// subscription that overtook its own avatar's teleport).</summary>
    public int MaxSubscribedZones { get; set; } = 512;
    public float MaxInterestRadius { get; set; } = 900f;
    /// <summary>Host: a player's position (default: the replication's focus: <see cref="NetReplication.FocusOf"/>, else its first owned object).</summary>
    public Func<NetPlayer, Vector3?>? FocusOf
    {
        get; set;
    }
    /// <summary>Host of a listen server: the host player's position (it competes for zones like a client). Null: the host only
    /// takes zones nobody else can (a dedicated server).</summary>
    public Func<Vector3?>? HostFocus
    {
        get; set;
    }
    /// <summary>Host: may this client own this zone (default: it subscribed it). <see cref="NetRecords"/> requires its records too.</summary>
    public Func<NetPlayer, int, int, bool>? CanOwn
    {
        get; set;
    }

    /// <summary>A zone changed owner (host: decided; client: told).</summary>
    public event Action<NetZoneOwnerChange>? OwnerChanged;
    /// <summary>Client: this peer subscribed (true) or unsubscribed a zone.</summary>
    public event Action<int, int, bool>? LocalSubscriptionChanged;
    /// <summary>Host: a client subscribed (true) or unsubscribed a zone.</summary>
    public event Action<NetPlayer, int, int, bool>? ClientSubscriptionChanged;

    public long OwnerChanges
    {
        get; private set;
    }
    public long SubscriptionsRefused
    {
        get; private set;
    }
    public double LastEvaluateMs
    {
        get; private set;
    }

    private sealed class Zone
    {
        public int Owner = -1; public int Challenger = int.MinValue; public double ChallengeSince;
    }
    private readonly Dictionary<long, Zone> _zones = new();               // host: zones with a client owner or a challenge
    private readonly Dictionary<long, int> _owners = new();               // every peer: zone → client owner (absent = host)
    private readonly Dictionary<int, HashSet<long>> _subs = new();        // host: player → subscribed zones
    private readonly HashSet<long> _mine = new();                         // client: zones I subscribed
    private readonly HashSet<long> _cand = new();
    private readonly List<(long Key, int Owner)> _changes = new();
    private readonly List<long> _drop = new();
    private double _lastEval = double.NegativeInfinity;
    private readonly Action _engineEnd;
    private bool _disposed;

    public NetZones(NetReplication replication, float zoneSize = 64f)
    {
        Replication = replication ?? throw new ArgumentNullException(nameof(replication));
        Session = replication.Session;
        if (Session.Messages.Find(ZonesMsg) == null)
            throw new InvalidOperationException("net: call NetZones.RegisterMessages(registry) before the session starts");
        ZoneSize = zoneSize;
        replication.Interest = this;
        Session.OnRaw(ZonesMsg, OnMsg);
        Session.PlayerJoined += OnJoined;
        Session.PlayerLeft += OnLeft;
        Session.Disconnected += OnEnded;
        Session.Connected += OnConnected;
        replication.Spawned += OnSpawned;
        _engineEnd = Update;
        Session.EndOfFrame += _engineEnd;   // before the replication's Update when it is attached after this (see Update)
    }

    // ───────────────────────────── keys ─────────────────────────────

    public static long Key(int zx, int zz) => StreamChunk.Pack(zx, zz);
    public static (int Zx, int Zz) Unkey(long key) => StreamChunk.Unpack(key);
    public (int Zx, int Zz) ZoneOf(Vector3 p) => ((int)MathF.Floor(p.X / ZoneSize), (int)MathF.Floor(p.Z / ZoneSize));
    public long KeyOf(Vector3 p)
    {
        var (x, z) = ZoneOf(p);
        return Key(x, z);
    }
    public Vector3 CenterOf(int zx, int zz) => new((zx + 0.5f) * ZoneSize, 0, (zz + 0.5f) * ZoneSize);

    // ───────────────────────────── queries ─────────────────────────────

    /// <summary>The peer that simulates zone (zx, zz): a player id, or −1 for the host.</summary>
    public int OwnerOf(int zx, int zz) => _owners.TryGetValue(Key(zx, zz), out int o) ? o : -1;
    public int OwnerAt(Vector3 p)
    {
        var (x, z) = ZoneOf(p);
        return OwnerOf(x, z);
    }
    /// <summary>Does this peer simulate the zone? (Gate world timers on it: spawners, raids, station ticks.)</summary>
    public bool IsAuthority(int zx, int zz)
    {
        int o = OwnerOf(zx, zz);
        if (Session.IsHost)
            return o < 0;
        return Session.LocalPlayer != null && o == Session.LocalPlayer.Id;
    }
    public bool IsAuthority(Vector3 p)
    {
        var (x, z) = ZoneOf(p);
        return IsAuthority(x, z);
    }
    /// <summary>Zones a client owns now (every peer knows the table).</summary>
    public IEnumerable<(int Zx, int Zz, int Owner)> ClientOwnedZones
    {
        get
        {
            foreach (var (k, o) in _owners)
            {
                var (x, z) = Unkey(k);
                yield return (x, z, o);
            }
        }
    }
    public int ClientOwnedZoneCount => _owners.Count;

    /// <summary>Client: did this peer subscribe the zone? Host: did <paramref name="player"/>?</summary>
    public bool IsSubscribed(int zx, int zz) => _mine.Contains(Key(zx, zz));
    public bool IsSubscribed(NetPlayer player, int zx, int zz) => _subs.TryGetValue(player.Id, out var s) && s.Contains(Key(zx, zz));
    public int SubscribedCount(NetPlayer player) => _subs.TryGetValue(player.Id, out var s) ? s.Count : 0;
    public int LocalSubscribedCount => _mine.Count;
    public IEnumerable<long> LocalSubscriptions => _mine;
    public IEnumerable<long> SubscriptionsOf(NetPlayer player) => _subs.TryGetValue(player.Id, out var s) ? s : Array.Empty<long>();

    /// <summary>INetInterest (snapshot jobs, read-only): an object is relevant to a client only in a zone it subscribed.</summary>
    public bool IsRelevant(int playerId, Vector3 position)
        => _subs.TryGetValue(playerId, out var s) && s.Contains(KeyOf(position));

    // ───────────────────────────── client: interest ─────────────────────────────

    /// <summary>Client: interest in zone (zx, zz) — its records come (NetRecords), its objects become relevant, it may own it.</summary>
    public void Subscribe(int zx, int zz)
    {
        if (Session.IsHost || !_mine.Add(Key(zx, zz)))
            return;
        Send(ZSub, zx, zz);
        LocalSubscriptionChanged?.Invoke(zx, zz, true);
    }

    public void Unsubscribe(int zx, int zz)
    {
        if (Session.IsHost || !_mine.Remove(Key(zx, zz)))
            return;
        Send(ZUnsub, zx, zz);
        LocalSubscriptionChanged?.Invoke(zx, zz, false);
    }

    private void Send(byte sub, int zx, int zz)
    {
        if (!Session.IsConnected)
            return;
        Span<byte> b = stackalloc byte[24];
        var w = new NetWriter(b);
        w.WriteByte(sub);
        w.WriteVarInt(zx);
        w.WriteVarInt(zz);
        Session.SendRawToHost(ZonesMsg, w.WrittenSpan);
    }

    /// <summary>[wyrdmark-netzones] Client: a <see cref="WorldStreamer"/> layer whose resident chunks are this client's zones — add it
    /// to the game's streamer and the interest follows the streamer (its radius, hysteresis, prefetch along the velocity).</summary>
    public StreamLayer<NetZoneSlot> CreateInterestLayer(float radius, string id = "net.zones")
    {
        return new StreamLayer<NetZoneSlot>
        {
            Id = id,
            ChunkSize = ZoneSize,
            Radius = radius,
            Order = -10,
            Create = static () => new NetZoneSlot(),
            Build = (c, d, b) => { d.Zx = c.X; d.Zz = c.Z; Subscribe(c.X, c.Z); return true; },
            Release = (c, d) => Unsubscribe(c.X, c.Z),
        };
    }

    // ───────────────────────────── messages ─────────────────────────────

    private void OnMsg(NetPlayer from, ref NetReader r)
    {
        byte sub = r.ReadByte();
        if (r.Failed)
            return;
        if (Session.IsHost)
        {
            if (sub != ZSub && sub != ZUnsub)
                return;
            int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt();
            if (r.Failed)
                return;
            HostSubscription(from, zx, zz, sub == ZSub);
            return;
        }
        if (sub == ZRefused)
        {
            int rx = (int)r.ReadVarInt(), rz = (int)r.ReadVarInt();
            if (!r.Failed && _mine.Remove(Key(rx, rz)))
            {
                SubscriptionsRefused++;
                LocalSubscriptionChanged?.Invoke(rx, rz, false);
            }
            return;
        }
        if (sub != ZOwners)
            return;
        int n = r.ReadVarCount(1 << 20);
        bool full = r.ReadBool();
        if (r.Failed)
            return;
        if (full)
        {
            foreach (var (k, o) in _owners)
            {
                var (x, z) = Unkey(k);
                RaiseOwner(new NetZoneOwnerChange(x, z, o, -1));
            }
            _owners.Clear();
        }
        for (int i = 0; i < n && !r.Failed; i++)
        {
            int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt(), owner = (int)r.ReadVarUInt() - 1;
            if (r.Failed)
                break;
            long k = Key(zx, zz);
            int old = _owners.TryGetValue(k, out int o) ? o : -1;
            if (owner >= 0)
                _owners[k] = owner;
            else
                _owners.Remove(k);
            if (old != owner)
                RaiseOwner(new NetZoneOwnerChange(zx, zz, old, owner));
        }
    }

    private void HostSubscription(NetPlayer from, int zx, int zz, bool on)
    {
        if (!_subs.TryGetValue(from.Id, out var set))
            _subs[from.Id] = set = new HashSet<long>();
        long k = Key(zx, zz);
        if (on)
        {
            if (set.Contains(k))
                return;
            var f = Focus(from);
            if (set.Count >= MaxSubscribedZones || (f is { } fp && Dist2D(fp, CenterOf(zx, zz)) > 2 * MaxInterestRadius))
            {
                SubscriptionsRefused++;
                Span<byte> b = stackalloc byte[24];
                var w = new NetWriter(b);
                w.WriteByte(ZRefused);
                w.WriteVarInt(zx);
                w.WriteVarInt(zz);
                Session.SendRaw(from, ZonesMsg, w.WrittenSpan);
                return;
            }
            set.Add(k);
        }
        else if (!set.Remove(k))
            return;
        try
        {
            ClientSubscriptionChanged?.Invoke(from, zx, zz, on);
        }
        catch (Exception e) { Console.Error.WriteLine("[net] zones: ClientSubscriptionChanged threw: " + e.Message); }
    }

    /// <summary>Client: zones subscribed before the join completed (a streamer that ran first) go to the host now.</summary>
    private void OnConnected()
    {
        if (Session.IsHost)
            return;
        foreach (var k in _mine)
        {
            var (x, z) = Unkey(k);
            Send(ZSub, x, z);
        }
    }

    private void OnJoined(NetPlayer p)
    {
        if (!Session.IsHost || p.IsLocal)
            return;
        // the whole owner table for the newcomer
        var w = NetWriter.Rent(16 + _owners.Count * 8);
        try
        {
            w.WriteByte(ZOwners);
            w.WriteVarUInt((ulong)_owners.Count);
            w.WriteBool(true);
            foreach (var (k, o) in _owners)
            {
                var (x, z) = Unkey(k);
                w.WriteVarInt(x);
                w.WriteVarInt(z);
                w.WriteVarUInt((ulong)(o + 1));
            }
            Session.SendRaw(p, ZonesMsg, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    private void OnLeft(NetPlayer p, NetDisconnectReason why)
    {
        if (!Session.IsHost)
            return;
        _subs.Remove(p.Id);
        _lastEval = double.NegativeInfinity;   // re-own its zones at once
    }

    private void OnEnded(NetDisconnectReason why, string? text)
    {
        if (Session.IsHost)
            return;
        foreach (var (k, o) in _owners)
        {
            var (x, z) = Unkey(k);
            RaiseOwner(new NetZoneOwnerChange(x, z, o, -1));
        }
        _owners.Clear();
        _mine.Clear();
    }

    private void OnSpawned(NetIdentity id)
    {
        // a zone-governed object spawned on the host goes to its zone's owner at once
        if (!Session.IsHost || !id.ZoneGoverned)
            return;
        var p = Replication.HostPositionOf(id);
        id.Zone = KeyOf(p);
        int owner = _owners.TryGetValue(id.Zone, out int o) ? o : -1;
        if (owner >= 0)
            Replication.TransferAuthority(id, PlayerById(owner));
    }

    private void RaiseOwner(in NetZoneOwnerChange c)
    {
        OwnerChanges++;
        if (OwnerChanged == null)
            return;
        try
        {
            OwnerChanged(c);
        }
        catch (Exception e) { Console.Error.WriteLine("[net] zones: OwnerChanged threw: " + e.Message); }
    }

    // ───────────────────────────── host: ownership ─────────────────────────────

    /// <summary>Host: one ownership pass if <see cref="EvaluateInterval"/> passed (runs at the end of every engine frame when the
    /// session is attached; call it yourself otherwise, before <see cref="NetReplication.Update"/>).</summary>
    public void Update()
    {
        if (_disposed || !Session.IsHost || !Session.IsConnected)
            return;
        double now = Session.HostTime;
        if (now - _lastEval < EvaluateInterval)
            return;
        _lastEval = now;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        EvaluateOwners(now);
        PlaceObjects();
        LastEvaluateMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>Host: runs an ownership pass now (tests, after a teleport).</summary>
    public void EvaluateNow()
    {
        _lastEval = double.NegativeInfinity;
        Update();
    }

    private Vector3? Focus(NetPlayer p)
    {
        if (FocusOf?.Invoke(p) is { } f)
            return f;
        return Replication.FocusDefault(p);
    }

    private static float Dist2D(Vector3 a, Vector3 b)
    {
        float dx = a.X - b.X, dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private readonly List<(NetPlayer P, Vector3 F)> _foci = new();

    private void EvaluateOwners(double now)
    {
        _foci.Clear();
        var players = Session.Players;
        for (int pi = 0; pi < players.Count; pi++)
        {
            var p = players[pi];
            if (p.IsLocal || !p.IsConnected)
                continue;
            if (Focus(p) is { } f)
                _foci.Add((p, f));
        }
        Vector3? hostFocus = HostFocus?.Invoke();
        _cand.Clear();
        foreach (var s in _subs.Values)
        foreach (var k in s)
            _cand.Add(k);
        foreach (var k in _owners.Keys)
            _cand.Add(k);
        _changes.Clear();
        float keep = OwnRadius * (1 + OwnHysteresis);
        foreach (var k in _cand)
        {
            var (zx, zz) = Unkey(k);
            var c = CenterOf(zx, zz);
            int cur = _owners.TryGetValue(k, out int co) ? co : -1;
            // the nearest eligible client
            int best = -1;
            float bestD = float.MaxValue, curD = float.MaxValue;
            for (int fi = 0; fi < _foci.Count; fi++)
            {
                var (p, f) = _foci[fi];
                float d = Dist2D(f, c);
                bool sub = _subs.TryGetValue(p.Id, out var ss) && ss.Contains(k);
                if (!sub || (CanOwn != null && !CanOwn(p, zx, zz)))
                    continue;
                if (p.Id == cur && d <= keep)
                    curD = d;
                if (d <= OwnRadius && (d < bestD || (d == bestD && p.Id < best)))
                {
                    best = p.Id;
                    bestD = d;
                }
            }
            if (hostFocus is { } hf)
            {
                float d = Dist2D(hf, c);
                if (cur < 0 && d <= keep)
                    curD = d;
                if (d <= OwnRadius && d < bestD)
                {
                    best = -1;
                    bestD = d;
                }
            }
            int next;
            bool curValid = curD != float.MaxValue && (cur >= 0 || hostFocus != null);
            if (curValid)
            {
                if (best != cur && bestD < curD - HandoverMargin)
                {
                    var z = Get(k);
                    if (z.Challenger != best)
                    {
                        z.Challenger = best;
                        z.ChallengeSince = now;
                    }
                    next = now - z.ChallengeSince >= HandoverDelay ? best : cur;
                }
                else
                {
                    if (_zones.TryGetValue(k, out var z))
                        z.Challenger = int.MinValue;
                    next = cur;
                }
            }
            else
                next = bestD != float.MaxValue ? best : -1;
            if (next != cur)
            {
                _changes.Add((k, next));
                if (_zones.TryGetValue(k, out var z))
                    z.Challenger = int.MinValue;
            }
        }
        // forget idle challenge records
        _drop.Clear();
        foreach (var (k, z) in _zones)
        if (z.Challenger == int.MinValue && !_owners.ContainsKey(k))
            _drop.Add(k);
        foreach (var k in _drop)
            _zones.Remove(k);
        if (_changes.Count == 0)
            return;
        var w = NetWriter.Rent(16 + _changes.Count * 10);
        try
        {
            w.WriteByte(ZOwners);
            w.WriteVarUInt((ulong)_changes.Count);
            w.WriteBool(false);
            foreach (var (k, o) in _changes)
            {
                int old = _owners.TryGetValue(k, out int oo) ? oo : -1;
                if (o >= 0)
                    _owners[k] = o;
                else
                    _owners.Remove(k);
                var (x, z) = Unkey(k);
                w.WriteVarInt(x);
                w.WriteVarInt(z);
                w.WriteVarUInt((ulong)(o + 1));
                RaiseOwner(new NetZoneOwnerChange(x, z, old, o));
            }
            Session.SendRawToAll(ZonesMsg, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    private Zone Get(long k)
    {
        if (!_zones.TryGetValue(k, out var z))
            _zones[k] = z = new Zone();
        return z;
    }

    private void PlaceObjects()
    {
        var list = Replication.Governed;
        float half = ZoneSize * 0.5f, margin = BorderMargin;
        for (int i = 0; i < list.Count; i++)
        {
            var id = list[i];
            var p = Replication.HostPositionOf(id);
            long key = id.Zone;
            if (key == long.MinValue)
                key = KeyOf(p);
            else
            {
                var (cx, cz) = Unkey(key);
                var c = CenterOf(cx, cz);
                if (MathF.Abs(p.X - c.X) > half + margin || MathF.Abs(p.Z - c.Z) > half + margin)
                    key = KeyOf(p);
            }
            id.Zone = key;
            int desired = _owners.TryGetValue(key, out int o) ? o : -1;
            if (id.HandingOver)
            {
                if (Replication.HandoverTargetOf(id) != desired)
                    Replication.TransferAuthority(id, PlayerById(desired));
                continue;
            }
            if (Replication.AuthorityOf(id) != desired)
                Replication.TransferAuthority(id, PlayerById(desired));
        }
    }

    private NetPlayer? PlayerById(int id)
    {
        if (id < 0)
            return null;
        var players = Session.Players;
        for (int i = 0; i < players.Count; i++)
        if (players[i].Id == id)
            return players[i];
        return null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Session.EndOfFrame -= _engineEnd;
        Session.PlayerJoined -= OnJoined;
        Session.PlayerLeft -= OnLeft;
        Session.Disconnected -= OnEnded;
        Session.Connected -= OnConnected;
        Replication.Spawned -= OnSpawned;
        if (Replication.Interest == this)
            Replication.Interest = null;
    }
}

/// <summary>[wyrdmark-netzones] The payload of a <see cref="NetZones.CreateInterestLayer"/> chunk (the zone it stands for).</summary>
public sealed class NetZoneSlot
{
    public int Zx, Zz;
}
