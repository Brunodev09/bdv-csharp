// [wyrdmark-netzones] NetRecords: the replicated, zone-partitioned record store of an open world — building pieces, terrain
// edit tiles, removed vegetation, containers — as reliable ordered operation streams the host sequences per zone (validated,
// conflict-safe: insert / take / compare-and-set), applied optimistically on the submitting client (confirmed state + its own
// pending ops, rebuilt when the host's order differs), resynced when a client enters a zone (the zone's ChunkStore section bytes,
// or only the ops it missed), persisted through ChunkStore with the very same bytes. Doc: docs/native/netzones.md §4.
using System.Buffers;
using System.Numerics;
using BdvEngine.Streaming;

namespace BdvEngine.Net;

/// <summary>[wyrdmark-netzones] A section of a zone changed on this peer: <see cref="Op"/> was applied to <see cref="Visible"/>
/// (empty with <see cref="Rebuilt"/>: the whole section may differ — re-read it).</summary>
public readonly ref struct NetRecordChange
{
    public int Zx
    {
        get; init;
    }
    public int Zz
    {
        get; init;
    }
    public string Section
    {
        get; init;
    }
    public int SectionIndex
    {
        get; init;
    }
    /// <summary>What the game shows: the confirmed state plus this client's pending ops.</summary>
    public NetSection Visible
    {
        get; init;
    }
    public ReadOnlySpan<byte> Op
    {
        get; init;
    }
    public bool Rebuilt
    {
        get; init;
    }
    /// <summary>This peer's own op, applied before the host confirmed it.</summary>
    public bool Speculative
    {
        get; init;
    }
    /// <summary>Who submitted it (−1 the host; unknown for rebuilds).</summary>
    public int Submitter
    {
        get; init;
    }
}

public delegate void NetRecordChanged(in NetRecordChange change);

/// <summary>[wyrdmark-netzones] Host: accept (true) or refuse an op before it is applied (game rules: build permission, wards).</summary>
public delegate bool NetRecordValidator(NetPlayer from, int zx, int zz, string section, NetSection current, ReadOnlySpan<byte> op);

/// <summary>
/// [wyrdmark-netzones] The replicated record store.
/// <code>
/// NetRecords.RegisterMessages(reg);                                             // every peer, before the session starts
/// var records = new NetRecords(session, zones);                                 // zones: interest + ownership (or null)
/// records.Define("pieces", () => new NetKeyedSection());                         // every peer, same order
/// records.Define("veg.removed", () => new NetBitSection());
/// records.Define("terrain.edit", () => new NetTerrainSection());
/// records.Bind(store);                                                          // host: load zones lazily, SaveTo(store) writes them back
/// // any peer (a client applies it at once, the host confirms or refuses it):
/// records.Submit(zx, zz, "pieces", (ref NetWriter w) => NetKeyedSection.OpInsert(ref w, records.NewKey(), pieceBytes));
/// records.Changed += (in NetRecordChange c) => view.Refresh(c);
/// records.Get&lt;NetKeyedSection&gt;(zx, zz, "pieces")                                // the visible state
/// </code>
/// </summary>
public sealed class NetRecords : IDisposable
{
    public const ushort RecordsMsg = NetMessageRegistry.EngineIdBase + 8;
    public const ushort ResyncMsg = NetMessageRegistry.EngineIdBase + 9;
    private const byte MOps = 0, MSubmit = 1, MResult = 2, MWant = 3, MSynced = 4, MKeysWant = 5, MKeys = 6, MDrop = 7;
    private const byte RFull = 0, RDelta = 1;

    /// <summary>Registers the record messages (every peer, before the session starts).</summary>
    public static void RegisterMessages(NetMessageRegistry reg)
    {
        if (reg.Find(RecordsMsg) != null)
            return;
        reg.RegisterRaw(RecordsMsg, "records", NetChannel.ReliableOrdered);
        reg.RegisterRaw(ResyncMsg, "records.resync", NetChannel.ReliableUnordered);
    }

    public delegate void OpWriter(ref NetWriter w);

    private sealed class SectionDef
    {
        public string Name = ""; public int Index, Version; public Func<NetSection> Create = null!;
    }
    private sealed class Pending
    {
        public uint Seq; public int Section; public byte[] Op = null!; public int Len;
    }
    private struct LogOp
    {
        public uint Rev; public int Section, Submitter; public uint Seq; public byte[] Op; public int Len;
    }
    private struct Buffered
    {
        public uint Rev; public int Section, Submitter; public uint Seq; public byte[] Op; public int Len;
    }

    private sealed class Zone
    {
        public int Zx, Zz;
        public uint Rev;
        public NetSection?[] Conf = null!, Spec = null!;
        public List<Pending>? Pending;                 // client: my ops not yet confirmed (zone-local order)
        public LogOp[]? Log; public int LogHead, LogCount, LogBytes;   // host: the last ops (delta resyncs)
        public bool Dirty, Loaded;
        public List<NetPlayer>? Subs;                  // host: who receives its ops
        public bool Awaiting, Synced, Subscribed;      // client
        public ulong Epoch;                            // client: the host epoch its revision belongs to
        public List<Buffered>? Buf;                    // client: ops that came while a resync was awaited
        public double LastUse;
    }

    private sealed class Client
    {
        public NetPlayer Player = null!;
        public readonly HashSet<long> Synced = new();
        public readonly List<(long Key, bool Delta, uint From)> Queue = new();   // resyncs to send, nearest first
        public double Credit;
        public long ResyncBytes, OpBytes, Resyncs, DeltaResyncs;
    }

    private readonly List<SectionDef> _defs = new();
    private readonly Dictionary<string, SectionDef> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<long, Zone> _zones = new();
    private readonly Dictionary<int, Client> _clients = new();
    private readonly Dictionary<uint, (long Zone, int Section)> _pendingBySeq = new();
    private ChunkStore? _store;
    private uint _seq;
    private ulong _epoch;
    private ulong _nextKey = 1, _keyEnd = 1, _keyNext = 0, _keyNextEnd = 0;
    private bool _keysAsked;
    private readonly Action _engineEnd;
    private bool _disposed;
    private ulong _sectionHash;

    public NetSession Session
    {
        get;
    }
    public NetZones? Zones
    {
        get;
    }
    public NetReplication? Replication
    {
        get;
    }
    public float ZoneSize
    {
        get;
    }

    /// <summary>Host: resync bytes per second per client (zones entering a client's interest), on top of the snapshot budget
    /// share it takes while resyncs wait.</summary>
    public int ResyncBytesPerSecond { get; set; } = 48 * 1024;
    /// <summary>Host: no new resync while this many reliable bytes wait for a client's acks (keeps its link responsive).</summary>
    public int ResyncBacklog { get; set; } = 96 * 1024;
    /// <summary>Host: ops kept per zone for delta resyncs (a client that comes back gets only what it missed).</summary>
    public int LogOps { get; set; } = 256;
    public int LogBytesMax { get; set; } = 64 * 1024;
    /// <summary>Client: zones kept after leaving them (with their revision, for delta resyncs), least recently used dropped.</summary>
    public int MaxCachedZones { get; set; } = 2048;
    /// <summary>Key blocks a host hands out (<see cref="NewKey"/>).</summary>
    public int KeyBlock { get; set; } = 4096;
    /// <summary>Host: game rules over every op (after the built-in checks of the section).</summary>
    public NetRecordValidator? Validate
    {
        get; set;
    }

    /// <summary>Any section changed on this peer (confirmed, speculative, rebuilt, resynced).</summary>
    public event NetRecordChanged? Changed;
    /// <summary>Client: a zone's records arrived (full or delta resync) — it may own the zone from now on.</summary>
    public event Action<int, int>? ZoneSynced;
    /// <summary>Client: the host refused one of my ops (seq, zone, section): it was rolled back.</summary>
    public event Action<uint, int, int, string>? Rejected;
    /// <summary>Client: the host accepted one of my ops (seq).</summary>
    public event Action<uint>? Confirmed;
    /// <summary>The sequence number of the last op this peer submitted (client; 0 on the host) — matches <see cref="Confirmed"/> /
    /// <see cref="Rejected"/>.</summary>
    public uint LastSubmitted
    {
        get; private set;
    }

    // stats
    public long OpsApplied
    {
        get; private set;
    }
    public long OpsRejected
    {
        get; private set;
    }
    public long OpsBroadcast
    {
        get; private set;
    }
    public long Rebuilds
    {
        get; private set;
    }
    public long FullResyncs
    {
        get; private set;
    }
    public long DeltaResyncs
    {
        get; private set;
    }
    public long ResyncBytes
    {
        get; private set;
    }
    public long GapResyncs
    {
        get; private set;
    }
    public int ZoneCount => _zones.Count;
    public int PendingOps => _pendingBySeq.Count;
    public int QueuedResyncs
    {
        get
        {
            int n = 0;
            foreach (var c in _clients.Values)
                n += c.Queue.Count;
            return n;
        }
    }

    public NetRecords(NetSession session, NetZones? zones = null, NetReplication? replication = null, float zoneSize = 0)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        if (session.Messages.Find(RecordsMsg) == null)
            throw new InvalidOperationException("net: call NetRecords.RegisterMessages(registry) before the session starts");
        Zones = zones;
        Replication = replication ?? zones?.Replication;
        ZoneSize = zoneSize > 0 ? zoneSize : zones?.ZoneSize ?? 64f;
        _epoch = (ulong)System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue) << 32 | (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue);
        session.OnRaw(RecordsMsg, OnMsg);
        session.OnRaw(ResyncMsg, OnResync);
        session.PlayerJoined += OnJoined;
        session.PlayerLeft += OnLeft;
        session.Disconnected += OnEnded;
        session.Connected += OnConnected;
        if (zones != null)
        {
            zones.LocalSubscriptionChanged += OnLocalSub;
            zones.ClientSubscriptionChanged += OnClientSub;
            zones.CanOwn = (p, x, z) => IsSynced(p, x, z);
        }
        _engineEnd = Update;
        session.EndOfFrame += _engineEnd;
        foreach (var p in session.Players)
            OnJoined(p);
    }

    // ───────────────────────────── sections ─────────────────────────────

    /// <summary>Defines a section (every peer, in the same order, before records flow). <paramref name="version"/> goes into the
    /// ChunkStore section and the wire check.</summary>
    public NetRecords Define(string name, Func<NetSection> create, int version = 1)
    {
        if (_byName.ContainsKey(name))
            throw new InvalidOperationException($"net: section '{name}' is defined twice");
        var d = new SectionDef { Name = name, Index = _defs.Count, Version = version, Create = create };
        _defs.Add(d);
        _byName[name] = d;
        ulong h = 14695981039346656037UL;
        foreach (var s in _defs)
        {
            foreach (char ch in s.Name)
            {
                h ^= ch;
                h *= 1099511628211UL;
            }
            h ^= (ulong)s.Version;
            h *= 1099511628211UL;
            h ^= (ulong)s.Create().GetType().FullName!.Length;
            h *= 1099511628211UL;
        }
        _sectionHash = h;
        _store?.Section(name, version);
        return this;
    }

    public IReadOnlyList<string> SectionNames
    {
        get
        {
            var l = new List<string>();
            foreach (var d in _defs)
                l.Add(d.Name);
            return l;
        }
    }

    /// <summary>Host: persistence. Zones load lazily from the store; <see cref="SaveTo"/> writes the changed ones back (section bytes
    /// = <see cref="NetSection.Write"/>, the same bytes a resync sends). The store's chunk size must be the zone size.</summary>
    public void Bind(ChunkStore store)
    {
        if (Math.Abs(store.ChunkSize - ZoneSize) > 1e-3)
            throw new ArgumentException($"net: the store's chunks ({store.ChunkSize} m) are not the zones ({ZoneSize} m)");
        _store = store;
        foreach (var d in _defs)
            store.Section(d.Name, d.Version);
        if (store.Global.TryRead("net.records", out var r))
        {
            try
            {
                _nextKey = Math.Max(_nextKey, r.VarUInt());
            }
            catch (FormatException) { }
        }
    }

    /// <summary>Host: writes every changed zone into the store (main thread; then <c>store.SaveAsync()</c>). Returns zones written.</summary>
    public int SaveTo(ChunkStore? store = null)
    {
        store ??= _store ?? throw new InvalidOperationException("net: no store bound");
        int n = 0;
        using var w = new ChunkWriter(1024);
        foreach (var z in _zones.Values)
        {
            if (!z.Dirty)
                continue;
            z.Dirty = false;
            n++;
            for (int i = 0; i < _defs.Count; i++)
            {
                var s = z.Conf[i];
                if (s == null || s.IsEmpty)
                {
                    store.Remove(z.Zx, z.Zz, _defs[i].Name);
                    continue;
                }
                w.Reset();
                s.Write(w);
                store.Write(z.Zx, z.Zz, _defs[i].Name, w.Written);
            }
        }
        store.Global.Write("net.records", gw => gw.VarUInt(_nextKey));
        return n;
    }

    // ───────────────────────────── reads ─────────────────────────────

    /// <summary>The visible state of a section (confirmed + this client's pending ops), or null when the zone is unknown here.</summary>
    public T? Get<T>(int zx, int zz, string section) where T : NetSection
    {
        if (!_byName.TryGetValue(section, out var d))
            return null;
        var z = Find(zx, zz, load: Session.IsHost);
        if (z == null)
            return null;
        return (T?)(z.Spec[d.Index] ?? z.Conf[d.Index] ?? (Session.IsHost ? Section(z, d.Index) : null));
    }

    /// <summary>The confirmed state (the host's order; what saves and digests use).</summary>
    public T? GetConfirmed<T>(int zx, int zz, string section) where T : NetSection
    {
        if (!_byName.TryGetValue(section, out var d))
            return null;
        var z = Find(zx, zz, load: Session.IsHost);
        return z == null ? null : (T?)z.Conf[d.Index];
    }

    /// <summary>The confirmed canonical bytes of a section (= the ChunkStore section; empty when empty / unknown).</summary>
    public byte[] CanonicalBytes(int zx, int zz, string section)
    {
        if (!_byName.TryGetValue(section, out var d))
            return Array.Empty<byte>();
        var z = Find(zx, zz, load: Session.IsHost);
        var s = z?.Conf[d.Index];
        if (s == null || s.IsEmpty)
            return Array.Empty<byte>();
        using var w = new ChunkWriter(256);
        s.Write(w);
        return w.ToArray();
    }

    /// <summary>A digest of a zone's confirmed sections (FNV-1a 64 of every section's canonical bytes): equal on every peer that
    /// is synced to the same revision.</summary>
    public ulong ZoneDigest(int zx, int zz)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < _defs.Count; i++)
        {
            var b = CanonicalBytes(zx, zz, _defs[i].Name);
            h ^= (ulong)b.Length;
            h *= 1099511628211UL;
            foreach (byte x in b)
            {
                h ^= x;
                h *= 1099511628211UL;
            }
        }
        return h;
    }

    /// <summary>The zone's revision (ops applied) on this peer.</summary>
    public uint RevisionOf(int zx, int zz) => _zones.TryGetValue(NetZones.Key(zx, zz), out var z) ? z.Rev : 0;
    /// <summary>Client: has the zone been resynced and is it current (subscribed)?</summary>
    public bool IsSynced(int zx, int zz) => _zones.TryGetValue(NetZones.Key(zx, zz), out var z) && z.Synced && z.Subscribed && !z.Awaiting;
    /// <summary>Host: has <paramref name="p"/> applied the zone's records?</summary>
    public bool IsSynced(NetPlayer p, int zx, int zz) => _clients.TryGetValue(p.Id, out var c) && c.Synced.Contains(NetZones.Key(zx, zz));
    /// <summary>Zones known here (host: loaded; client: synced or cached).</summary>
    public IEnumerable<(int Zx, int Zz)> KnownZones
    {
        get
        {
            foreach (var z in _zones.Values)
                yield return (z.Zx, z.Zz);
        }
    }

    private Zone? Find(int zx, int zz, bool load)
    {
        long k = NetZones.Key(zx, zz);
        if (_zones.TryGetValue(k, out var z))
            return z;
        if (!load)
            return null;
        return Load(zx, zz);
    }

    private Zone NewZone(int zx, int zz)
    {
        var z = new Zone { Zx = zx, Zz = zz, Conf = new NetSection?[_defs.Count], Spec = new NetSection?[_defs.Count] };
        _zones[NetZones.Key(zx, zz)] = z;
        return z;
    }

    private Zone Load(int zx, int zz)
    {
        var z = NewZone(zx, zz);
        z.Loaded = true;
        if (_store == null)
            return z;
        for (int i = 0; i < _defs.Count; i++)
        {
            if (!_store.TryRead(zx, zz, _defs[i].Name, out var r))
                continue;
            var s = Section(z, i);
            try
            {
                s.Read(ref r);
            }
            catch (FormatException e) { Console.Error.WriteLine($"[net] records: zone {zx},{zz} section {_defs[i].Name} did not load: {e.Message}"); s.Clear(); }
        }
        return z;
    }

    private NetSection Section(Zone z, int i)
    {
        var s = z.Conf[i];
        if (s != null)
            return s;
        s = _defs[i].Create();
        s.Place(z.Zx, z.Zz, ZoneSize);
        z.Conf[i] = s;
        return s;
    }

    // ───────────────────────────── keys ─────────────────────────────

    /// <summary>A record key unique in this world (host: its own counter, persisted in the store; clients: blocks handed out by the
    /// host, the next asked for early). 0 = none yet (a client right after joining).</summary>
    public ulong NewKey()
    {
        if (Session.IsHost || !Session.IsConnected)
            return _nextKey++;
        if (_nextKey >= _keyEnd && _keyNext != 0)
        {
            _nextKey = _keyNext;
            _keyEnd = _keyNextEnd;
            _keyNext = 0;
            _keysAsked = false;
        }
        if (_nextKey >= _keyEnd)
        {
            AskKeys();
            return 0;
        }
        ulong k = _nextKey++;
        if (_keyEnd - _nextKey < (ulong)KeyBlock / 4 && _keyNext == 0)
            AskKeys();
        return k;
    }

    private void AskKeys()
    {
        if (_keysAsked)
            return;
        _keysAsked = true;
        Span<byte> b = stackalloc byte[2];
        b[0] = MKeysWant;
        Session.SendRawToHost(RecordsMsg, b[..1]);
    }

    private void SendKeys(NetPlayer to)
    {
        ulong start = _nextKey;
        _nextKey += (ulong)KeyBlock;
        Span<byte> b = stackalloc byte[24];
        var w = new NetWriter(b);
        w.WriteByte(MKeys);
        w.WriteVarUInt(start);
        w.WriteVarUInt((ulong)KeyBlock);
        Session.SendRaw(to, RecordsMsg, w.WrittenSpan);
    }

    // ───────────────────────────── writes ─────────────────────────────

    /// <summary>Submits an op on a section of zone (zx, zz), written by <paramref name="write"/>. Host: validated and applied now
    /// (true = accepted). Client: applied to the visible state at once (true = sent), confirmed or rolled back by the host.</summary>
    public bool Submit(int zx, int zz, string section, OpWriter write)
    {
        var w = NetWriter.Rent(256);
        try
        {
            write(ref w);
            return Submit(zx, zz, section, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    public bool Submit(int zx, int zz, string section, ReadOnlySpan<byte> op)
    {
        if (!_byName.TryGetValue(section, out var d))
            throw new ArgumentException($"net: section '{section}' is not defined");
        if (Session.IsHost || !Session.IsConnected)
            return HostApply(Session.LocalPlayer, zx, zz, d.Index, op, 0) == 1;
        uint seq = ++_seq;
        LastSubmitted = seq;
        var z = Find(zx, zz, load: false) ?? NewZone(zx, zz);
        var p = new Pending { Seq = seq, Section = d.Index, Op = ArrayPool<byte>.Shared.Rent(Math.Max(1, op.Length)), Len = op.Length };
        op.CopyTo(p.Op);
        (z.Pending ??= new List<Pending>()).Add(p);
        _pendingBySeq[seq] = (NetZones.Key(zx, zz), d.Index);
        // speculative: on top of what this client has (a zone it does not have shows nothing until it syncs)
        if (z.Synced || z.Subscribed)
        {
            var spec = SpecOf(z, d.Index);
            var r = new NetReader(op);
            if (spec.Apply(ref r))
                Raise(z, d.Index, spec, op, rebuilt: false, speculative: true, Session.LocalPlayer!.Id);
            else
                Rebuild(z, d.Index);   // invalid against what we see: show the confirmed state (the host will refuse it)
        }
        var mw = NetWriter.Rent(op.Length + 32);
        try
        {
            mw.WriteByte(MSubmit);
            mw.WriteVarInt(zx);
            mw.WriteVarInt(zz);
            mw.WriteVarUInt((ulong)d.Index);
            mw.WriteVarUInt(seq);
            mw.WriteBytes(op);
            Session.SendRawToHost(RecordsMsg, mw.WrittenSpan);
        }
        finally { mw.Dispose(); }
        return true;
    }

    private NetSection SpecOf(Zone z, int i)
    {
        var s = z.Spec[i];
        if (s != null)
            return s;
        s = _defs[i].Create();
        s.Place(z.Zx, z.Zz, ZoneSize);
        if (z.Conf[i] is { } c)
            c.CopyTo(s);
        z.Spec[i] = s;
        return s;
    }

    /// <summary>Host: validate, apply, log, broadcast. 1 accepted, 0 refused.</summary>
    private int HostApply(NetPlayer? from, int zx, int zz, int si, ReadOnlySpan<byte> op, uint seq)
    {
        var z = Find(zx, zz, load: true)!;
        var s = Section(z, si);
        z.LastUse = Session.LocalTime;
        if (Validate != null && from != null)
        {
            bool ok;
            try
            {
                ok = Validate(from, zx, zz, _defs[si].Name, s, op);
            }
            catch (Exception e) { ok = false; Console.Error.WriteLine("[net] records: Validate threw: " + e.Message); }
            if (!ok)
            {
                OpsRejected++;
                return 0;
            }
        }
        var r = new NetReader(op);
        if (!s.Apply(ref r))
        {
            OpsRejected++;
            return 0;
        }
        uint rev = ++z.Rev;
        z.Dirty = true;
        OpsApplied++;
        int submitter = from == null || from.IsLocal ? -1 : from.Id;
        AppendLog(z, rev, si, submitter, seq, op);
        Raise(z, si, s, op, rebuilt: false, speculative: false, submitter);
        if (z.Subs is { Count: > 0 } subs && Session.IsHost)
        {
            var w = NetWriter.Rent(op.Length + 40);
            try
            {
                w.WriteByte(MOps);
                w.WriteVarInt(zx);
                w.WriteVarInt(zz);
                w.WriteVarUInt(rev);
                w.WriteVarUInt((ulong)si);
                w.WriteVarUInt((ulong)(submitter + 1));
                w.WriteVarUInt(seq);
                w.WriteBytes(op);
                var msg = w.WrittenSpan;
                foreach (var p in subs)
                {
                    if (!Session.SendRaw(p, RecordsMsg, msg))
                        continue;
                    OpsBroadcast++;
                    Replication?.ChargeBandwidth(p, msg.Length + 6);
                    if (_clients.TryGetValue(p.Id, out var c))
                        c.OpBytes += msg.Length;
                }
            }
            finally { w.Dispose(); }
        }
        return 1;
    }

    private void AppendLog(Zone z, uint rev, int si, int submitter, uint seq, ReadOnlySpan<byte> op)
    {
        if (LogOps <= 0)
            return;
        z.Log ??= new LogOp[LogOps];
        if (z.LogCount == z.Log.Length || z.LogBytes + op.Length > LogBytesMax)
        {
            // drop the oldest (until it fits)
            while (z.LogCount > 0 && (z.LogCount == z.Log.Length || z.LogBytes + op.Length > LogBytesMax))
            {
                int o = (z.LogHead - z.LogCount + z.Log.Length) % z.Log.Length;
                z.LogBytes -= z.Log[o].Len;
                ArrayPool<byte>.Shared.Return(z.Log[o].Op);
                z.Log[o] = default;
                z.LogCount--;
            }
        }
        var b = ArrayPool<byte>.Shared.Rent(Math.Max(1, op.Length));
        op.CopyTo(b);
        z.Log[z.LogHead] = new LogOp { Rev = rev, Section = si, Submitter = submitter, Seq = seq, Op = b, Len = op.Length };
        z.LogHead = (z.LogHead + 1) % z.Log.Length;
        z.LogCount++;
        z.LogBytes += op.Length;
    }

    private void Raise(Zone z, int si, NetSection visible, ReadOnlySpan<byte> op, bool rebuilt, bool speculative, int submitter)
    {
        if (Changed == null)
            return;
        var c = new NetRecordChange { Zx = z.Zx, Zz = z.Zz, Section = _defs[si].Name, SectionIndex = si, Visible = visible, Op = op, Rebuilt = rebuilt, Speculative = speculative, Submitter = submitter };
        try
        {
            Changed(in c);
        }
        catch (Exception e) { Console.Error.WriteLine("[net] records: Changed threw: " + e); }
    }

    // ───────────────────────────── messages ─────────────────────────────

    private void OnMsg(NetPlayer from, ref NetReader r)
    {
        byte m = r.ReadByte();
        if (r.Failed)
            return;
        if (Session.IsHost)
        {
            HostMsg(from, m, ref r);
            return;
        }
        switch (m)
        {
            case MOps:
                {
                    int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt();
                    uint rev = (uint)r.ReadVarUInt();
                    int si = (int)r.ReadVarUInt();
                    int submitter = (int)r.ReadVarUInt() - 1;
                    uint seq = (uint)r.ReadVarUInt();
                    var op = r.ReadBytes(1 << 20);
                    if (r.Failed || (uint)si >= (uint)_defs.Count)
                        return;
                    ClientOp(zx, zz, rev, si, submitter, seq, op);
                    break;
                }
            case MResult:
                {
                    uint seq = (uint)r.ReadVarUInt();
                    bool ok = r.ReadBool();
                    if (r.Failed || !_pendingBySeq.Remove(seq, out var where))
                        return;
                    if (!_zones.TryGetValue(where.Zone, out var z))
                        return;
                    _rejecting = !ok;
                    RemovePending(z, seq);
                    _rejecting = false;
                    if (!ok)
                    {
                        OpsRejected++;
                        Rebuild(z, where.Section);
                        try
                        {
                            Rejected?.Invoke(seq, z.Zx, z.Zz, _defs[where.Section].Name);
                        }
                        catch { }
                    }
                    else if (!HasPending(z, where.Section))
                        z.Spec[where.Section] = null;
                    break;
                }
            case MKeys:
                {
                    ulong start = r.ReadVarUInt();
                    ulong n = r.ReadVarUInt();
                    if (r.Failed)
                        return;
                    if (_nextKey >= _keyEnd)
                    {
                        _nextKey = start;
                        _keyEnd = start + n;
                    }
                    else
                    {
                        _keyNext = start;
                        _keyNextEnd = start + n;
                    }
                    _keysAsked = false;
                    break;
                }
        }
    }

    private void HostMsg(NetPlayer from, byte m, ref NetReader r)
    {
        if (!_clients.TryGetValue(from.Id, out var c))
            return;
        switch (m)
        {
            case MSubmit:
                {
                    int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt();
                    int si = (int)r.ReadVarUInt();
                    uint seq = (uint)r.ReadVarUInt();
                    var op = r.ReadBytes(1 << 20);
                    if (r.Failed || (uint)si >= (uint)_defs.Count)
                        return;
                    int res = HostApply(from, zx, zz, si, op, seq);
                    Span<byte> b = stackalloc byte[16];
                    var w = new NetWriter(b);
                    w.WriteByte(MResult);
                    w.WriteVarUInt(seq);
                    w.WriteBool(res == 1);
                    Session.SendRaw(from, RecordsMsg, w.WrittenSpan);
                    break;
                }
            case MWant:
                {
                    int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt();
                    ulong epoch = r.ReadUInt64();
                    uint known = (uint)r.ReadVarUInt();
                    bool has = r.ReadBool();
                    ulong hash = r.ReadUInt64();
                    if (r.Failed)
                        return;
                    if (hash != _sectionHash)
                    {
                        Console.Error.WriteLine($"[net] records: {from} defines other sections (hash {hash:x} ≠ {_sectionHash:x}); no records for it");
                        return;
                    }
                    if (Zones != null && !Zones.IsSubscribed(from, zx, zz))
                        return;   // NetZones refused the zone (the client was told)
                    var z = Find(zx, zz, load: true)!;
                    z.Subs ??= new List<NetPlayer>();
                    if (!z.Subs.Contains(from))
                        z.Subs.Add(from);
                    z.LastUse = Session.LocalTime;
                    long k = NetZones.Key(zx, zz);
                    c.Synced.Remove(k);
                    // delta when the client's revision is still covered by the zone's log
                    bool delta = has && epoch == _epoch && known <= z.Rev && (known == z.Rev || LogCovers(z, known + 1));
                    c.Queue.RemoveAll(q => q.Key == k);
                    c.Queue.Add((k, delta, known));
                    break;
                }
            case MDrop:
                {
                    int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt();
                    if (r.Failed)
                        return;
                    Unsubscribe(c, NetZones.Key(zx, zz));
                    break;
                }
            case MSynced:
                {
                    int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt();
                    if (r.Failed)
                        return;
                    long k = NetZones.Key(zx, zz);
                    if (_zones.TryGetValue(k, out var z) && z.Subs != null && z.Subs.Contains(from))
                        c.Synced.Add(k);
                    break;
                }
            case MKeysWant:
                SendKeys(from);
                break;
        }
    }

    private static bool LogCovers(Zone z, uint rev)
    {
        if (z.Log == null || z.LogCount == 0)
            return false;
        int o = (z.LogHead - z.LogCount + z.Log.Length) % z.Log.Length;
        return z.Log[o].Rev <= rev;
    }

    private void Unsubscribe(Client c, long k)
    {
        c.Synced.Remove(k);
        c.Queue.RemoveAll(q => q.Key == k);
        if (_zones.TryGetValue(k, out var z))
        {
            z.Subs?.Remove(c.Player);
            z.LastUse = Session.LocalTime;
        }
    }

    // ───────────────────────────── client: ops and resyncs ─────────────────────────────

    private void ClientOp(int zx, int zz, uint rev, int si, int submitter, uint seq, ReadOnlySpan<byte> op)
    {
        var z = Find(zx, zz, load: false);
        if (z == null || !z.Subscribed)
            return;   // not ours (a late op after we left: the cache revision stays consistent)
        if (z.Awaiting)
        {
            var b = ArrayPool<byte>.Shared.Rent(Math.Max(1, op.Length));
            op.CopyTo(b);
            (z.Buf ??= new List<Buffered>()).Add(new Buffered { Rev = rev, Section = si, Submitter = submitter, Seq = seq, Op = b, Len = op.Length });
            return;
        }
        if (rev <= z.Rev)
        {
            if (submitter >= 0 && submitter == Session.LocalPlayer?.Id && _pendingBySeq.Remove(seq))
            {
                RemovePending(z, seq);
                if (!HasPending(z, si))
                    Rebuild(z, si);
            }
            return;
        }
        if (rev != z.Rev + 1)
        {
            GapResyncs++;
            Want(z, fresh: true);
            return;
        }   // a hole: start over from a full resync
        ApplyConfirmed(z, rev, si, submitter, seq, op);
    }

    private void ApplyConfirmed(Zone z, uint rev, int si, int submitter, uint seq, ReadOnlySpan<byte> op)
    {
        var s = Section(z, si);
        var r = new NetReader(op);
        if (!s.Apply(ref r))
            Console.Error.WriteLine($"[net] records: a confirmed op did not apply on zone {z.Zx},{z.Zz} {_defs[si].Name} (diverged sections?)");
        z.Rev = rev;
        OpsApplied++;
        bool mine = submitter >= 0 && Session.LocalPlayer != null && submitter == Session.LocalPlayer.Id;
        if (mine && _pendingBySeq.Remove(seq))
            RemovePending(z, seq);
        if (z.Spec[si] != null)
        {
            // what we show = confirmed + my pending ops, in my order. My own op confirmed (the host keeps my order): still true,
            // nothing visible changes. Someone else's op first: rebuild on the new confirmed state.
            if (mine)
            {
                if (!HasPending(z, si))
                    z.Spec[si] = null;
                return;
            }
            Rebuild(z, si);
            return;
        }
        Raise(z, si, s, op, rebuilt: false, speculative: false, submitter);
    }

    private static Pending? FirstPendingSection(Zone z, int si)
    {
        if (z.Pending == null)
            return null;
        foreach (var p in z.Pending)
        if (p.Section == si)
            return p;
        return null;
    }
    private static bool HasPending(Zone z, int si) => FirstPendingSection(z, si) != null;

    private void RemovePending(Zone z, uint seq)
    {
        if (z.Pending == null)
            return;
        if (!_rejecting)
        {
            try
            {
                Confirmed?.Invoke(seq);
            }
            catch { }
        }
        for (int i = 0; i < z.Pending.Count; i++)
            if (z.Pending[i].Seq == seq)
            {
                ArrayPool<byte>.Shared.Return(z.Pending[i].Op);
                z.Pending.RemoveAt(i);
                return;
            }
    }

    /// <summary>Client: what we show of a section = confirmed + my pending ops (in submit order).</summary>
    private void Rebuild(Zone z, int si)
    {
        Rebuilds++;
        if (!HasPending(z, si))
        {
            z.Spec[si] = null;
            var conf = Section(z, si);
            Raise(z, si, conf, default, rebuilt: true, speculative: false, -1);
            return;
        }
        var spec = z.Spec[si] ?? (z.Spec[si] = _defs[si].Create());
        spec.Place(z.Zx, z.Zz, ZoneSize);
        spec.Clear();
        Section(z, si).CopyTo(spec);
        foreach (var p in z.Pending!)
        {
            if (p.Section != si)
                continue;
            var r = new NetReader(p.Op.AsSpan(0, p.Len));
            spec.Apply(ref r);
        }
        Raise(z, si, spec, default, rebuilt: true, speculative: false, -1);
    }

    private void OnLocalSub(int zx, int zz, bool on)
    {
        var z = Find(zx, zz, load: false);
        if (on)
        {
            z ??= NewZone(zx, zz);
            z.Subscribed = true;
            z.LastUse = Session.LocalTime;
            Want(z, fresh: false);
        }
        else if (z != null)
        {
            z.Subscribed = false;
            z.Awaiting = false;
            ClearBuf(z);
            z.LastUse = Session.LocalTime;
            Span<byte> b = stackalloc byte[24];
            var w = new NetWriter(b);
            w.WriteByte(MDrop);
            w.WriteVarInt(zx);
            w.WriteVarInt(zz);
            Session.SendRawToHost(RecordsMsg, w.WrittenSpan);
        }
    }

    /// <summary>Client: explicit interest without <see cref="NetZones"/> (records only).</summary>
    public void Subscribe(int zx, int zz) => OnLocalSub(zx, zz, true);
    public void Unsubscribe(int zx, int zz) => OnLocalSub(zx, zz, false);

    private void Want(Zone z, bool fresh)
    {
        z.Awaiting = true;
        ClearBuf(z);
        bool has = !fresh && z.Synced && z.Epoch != 0;
        Span<byte> b = stackalloc byte[48];
        var w = new NetWriter(b);
        w.WriteByte(MWant);
        w.WriteVarInt(z.Zx);
        w.WriteVarInt(z.Zz);
        w.WriteUInt64(z.Epoch);
        w.WriteVarUInt(has ? z.Rev : 0);
        w.WriteBool(has);
        w.WriteUInt64(_sectionHash);
        Session.SendRawToHost(RecordsMsg, w.WrittenSpan);
    }

    private static void ClearBuf(Zone z)
    {
        if (z.Buf == null)
            return;
        foreach (var b in z.Buf)
            ArrayPool<byte>.Shared.Return(b.Op);
        z.Buf.Clear();
    }

    private void OnResync(NetPlayer from, ref NetReader r)
    {
        if (Session.IsHost)
            return;
        byte kind = r.ReadByte();
        int zx = (int)r.ReadVarInt(), zz = (int)r.ReadVarInt();
        ulong epoch = r.ReadUInt64();
        uint rev = (uint)r.ReadVarUInt();
        if (r.Failed)
            return;
        var z = Find(zx, zz, load: false);
        if (z == null || !z.Subscribed || !z.Awaiting)
            return;   // left meanwhile (a newer want is pending otherwise)
        if (kind == RFull)
        {
            ulong hash = r.ReadUInt64();
            int n = r.ReadVarCount(256);
            if (r.Failed || hash != _sectionHash)
                return;
            for (int i = 0; i < _defs.Count; i++)
                z.Conf[i]?.Clear();
            for (int i = 0; i < n && !r.Failed; i++)
            {
                int si = (int)r.ReadVarUInt();
                var bytes = r.ReadBytes(64 << 20);
                if (r.Failed || (uint)si >= (uint)_defs.Count)
                    return;
                var cr = new ChunkReader(bytes);
                try
                {
                    Section(z, si).Read(ref cr);
                }
                catch (FormatException e) { Console.Error.WriteLine($"[net] records: resync of {zx},{zz} {_defs[si].Name}: {e.Message}"); Section(z, si).Clear(); }
            }
            z.Rev = rev;
            FullResyncs++;
        }
        else
        {
            int n = r.ReadVarCount(1 << 16);
            if (r.Failed)
                return;
            if (rev != z.Rev || epoch != z.Epoch)
            {
                Want(z, fresh: true);
                return;
            }
            for (int i = 0; i < n && !r.Failed; i++)
            {
                uint orev = (uint)r.ReadVarUInt();
                int si = (int)r.ReadVarUInt();
                int sub = (int)r.ReadVarUInt() - 1;
                uint seq = (uint)r.ReadVarUInt();
                var op = r.ReadBytes(1 << 20);
                if (r.Failed || (uint)si >= (uint)_defs.Count)
                    return;
                if (orev != z.Rev + 1)
                {
                    Want(z, fresh: true);
                    return;
                }
                var s = Section(z, si);
                var or = new NetReader(op);
                s.Apply(ref or);
                z.Rev = orev;
                bool mine = sub >= 0 && sub == Session.LocalPlayer?.Id;
                if (mine && _pendingBySeq.Remove(seq))
                    RemovePending(z, seq);
            }
            DeltaResyncs++;
        }
        z.Epoch = epoch;
        ResyncBytes += r.Length;
        z.Awaiting = false;
        z.Synced = true;
        // ops that came meanwhile, in order
        if (z.Buf != null)
        {
            z.Buf.Sort(static (a, b) => a.Rev.CompareTo(b.Rev));
            foreach (var b in z.Buf)
            {
                bool mine = b.Submitter >= 0 && b.Submitter == Session.LocalPlayer?.Id;
                if (mine && _pendingBySeq.Remove(b.Seq))
                    RemovePending(z, b.Seq);   // (also when the resync already holds it)
                if (b.Rev <= z.Rev)
                    continue;
                if (b.Rev != z.Rev + 1)
                {
                    GapResyncs++;
                    ClearBuf(z);
                    Want(z, fresh: true);
                    return;
                }
                var s = Section(z, b.Section);
                var or = new NetReader(b.Op.AsSpan(0, b.Len));
                s.Apply(ref or);
                z.Rev = b.Rev;
            }
            ClearBuf(z);
        }
        for (int i = 0; i < _defs.Count; i++)
        {
            z.Spec[i] = null;
            if (HasPending(z, i))
                Rebuild(z, i);
            else
                Raise(z, i, Section(z, i), default, rebuilt: true, speculative: false, -1);
        }
        Span<byte> mb = stackalloc byte[24];
        var w = new NetWriter(mb);
        w.WriteByte(MSynced);
        w.WriteVarInt(zx);
        w.WriteVarInt(zz);
        Session.SendRawToHost(RecordsMsg, w.WrittenSpan);
        try
        {
            ZoneSynced?.Invoke(zx, zz);
        }
        catch (Exception e) { Console.Error.WriteLine("[net] records: ZoneSynced threw: " + e.Message); }
    }

    // ───────────────────────────── host: resync scheduling ─────────────────────────────

    /// <summary>Once per frame (attached to the session's end of frame): resyncs within each client's budget, nearest zone first;
    /// client-side cache trimming.</summary>
    public void Update()
    {
        if (_disposed || !Session.IsConnected)
            return;
        if (!Session.IsHost)
        {
            TrimCache();
            return;
        }
        double dt = Math.Clamp(Session.LocalTime - _lastUpdate, 0, 0.25);
        _lastUpdate = Session.LocalTime;
        if (IdleZoneSeconds > 0 && Session.LocalTime - _lastEvict > 5)
        {
            _lastEvict = Session.LocalTime;
            EvictIdle(IdleZoneSeconds);
        }
        foreach (var c in _clients.Values)
        {
            if (c.Player.IsLocal || c.Player.Connection == null)
                continue;
            double perSec = ResyncBytesPerSecond;
            c.Credit = Math.Min(c.Credit + perSec * dt, perSec * 0.25 + 4096);
            if (c.Queue.Count == 0 || c.Credit <= 0)
                continue;
            var f = Replication != null ? Replication.FocusDefault(c.Player) : null;
            for (int guard = 0; guard < 64 && c.Queue.Count > 0 && c.Credit > 0; guard++)
            {
                if (c.Player.Connection.ReliablePendingBytes > ResyncBacklog)
                    break;
                // nearest first
                int best = 0;
                if (f is { } fp && c.Queue.Count > 1)
                {
                    float bd = float.MaxValue;
                    for (int i = 0; i < c.Queue.Count; i++)
                    {
                        var (x, z) = NetZones.Unkey(c.Queue[i].Key);
                        float dx = (x + 0.5f) * ZoneSize - fp.X, dz = (z + 0.5f) * ZoneSize - fp.Z, d = dx * dx + dz * dz;
                        if (d < bd)
                        {
                            bd = d;
                            best = i;
                        }
                    }
                }
                var q = c.Queue[best];
                c.Queue.RemoveAt(best);
                int bytes = SendResync(c, q.Key, q.Delta, q.From);
                c.Credit -= bytes;
                Replication?.ChargeBandwidth(c.Player, bytes);
            }
        }
    }
    private double _lastUpdate;

    private readonly List<int> _secIdx = new();
    private int SendResync(Client c, long key, bool delta, uint from)
    {
        var (zx, zz) = NetZones.Unkey(key);
        var z = Find(zx, zz, load: true)!;
        if (z.Subs == null || !z.Subs.Contains(c.Player))
            return 0;
        var w = NetWriter.Rent(1024);
        try
        {
            if (delta)
            {
                w.WriteByte(RDelta);
                w.WriteVarInt(zx);
                w.WriteVarInt(zz);
                w.WriteUInt64(_epoch);
                w.WriteVarUInt(from);
                int n = 0;
                if (z.Log != null)
                    for (int i = 0; i < z.LogCount; i++)
                    {
                        var e = z.Log[(z.LogHead - z.LogCount + i + z.Log.Length) % z.Log.Length];
                        if (e.Rev > from)
                            n++;
                    }
                w.WriteVarUInt((ulong)n);
                if (z.Log != null)
                    for (int i = 0; i < z.LogCount; i++)
                    {
                        var e = z.Log[(z.LogHead - z.LogCount + i + z.Log.Length) % z.Log.Length];
                        if (e.Rev <= from)
                            continue;
                        w.WriteVarUInt(e.Rev);
                        w.WriteVarUInt((ulong)e.Section);
                        w.WriteVarUInt((ulong)(e.Submitter + 1));
                        w.WriteVarUInt(e.Seq);
                        w.WriteBytes(e.Op.AsSpan(0, e.Len));
                    }
                DeltaResyncs++;
                c.DeltaResyncs++;
            }
            else
            {
                w.WriteByte(RFull);
                w.WriteVarInt(zx);
                w.WriteVarInt(zz);
                w.WriteUInt64(_epoch);
                w.WriteVarUInt(z.Rev);
                w.WriteUInt64(_sectionHash);
                _secIdx.Clear();
                for (int i = 0; i < _defs.Count; i++)
                if (z.Conf[i] is { IsEmpty: false })
                    _secIdx.Add(i);
                w.WriteVarUInt((ulong)_secIdx.Count);
                using var cw = new ChunkWriter(1024);
                foreach (int i in _secIdx)
                {
                    cw.Reset();
                    z.Conf[i]!.Write(cw);
                    w.WriteVarUInt((ulong)i);
                    w.WriteBytes(cw.Written);
                }
                FullResyncs++;
                c.Resyncs++;
            }
            var msg = w.WrittenSpan;
            Session.SendRaw(c.Player, ResyncMsg, msg);
            ResyncBytes += msg.Length;
            c.ResyncBytes += msg.Length;
            return msg.Length;
        }
        finally { w.Dispose(); }
    }

    /// <summary>Host: resync bytes / op bytes / resync counts sent to a player (stats).</summary>
    public (long ResyncBytes, long OpBytes, long Full, long Delta, int Queued, int Synced) StatsOf(NetPlayer p)
        => _clients.TryGetValue(p.Id, out var c) ? (c.ResyncBytes, c.OpBytes, c.Resyncs, c.DeltaResyncs, c.Queue.Count, c.Synced.Count) : default;

    /// <summary>[wyrdmark-netzones] Host: zones nobody subscribes and nobody touched for <paramref name="idleSeconds"/> leave memory —
    /// saved ones (the store has them, they load again on demand) and empty ones (nothing to keep; a client's cached revision of
    /// one then gets a full resync). An unsaved zone with data stays. <see cref="Update"/> runs it every few seconds with
    /// <see cref="IdleZoneSeconds"/>. Returns the zones dropped.</summary>
    public int EvictIdle(double idleSeconds = 60)
    {
        if (!Session.IsHost)
            return 0;
        _evict.Clear();
        double now = Session.LocalTime;
        foreach (var (k, z) in _zones)
        {
            if (z.Subs is { Count: > 0 } || now - z.LastUse < idleSeconds)
                continue;
            bool empty = true;
            foreach (var s in z.Conf)
            if (s != null && !s.IsEmpty)
            {
                empty = false;
                break;
            }
            bool keep = empty ? (z.Dirty && _store != null)    // emptied since the last save: the save removes its sections first
                              : (z.Dirty || _store == null);   // unsaved data, or the only copy of it
            if (!keep)
                _evict.Add(k);
        }
        foreach (var k in _evict)
        {
            FreeLog(_zones[k]);
            _zones.Remove(k);
        }
        ZonesEvicted += _evict.Count;
        return _evict.Count;
    }
    private readonly List<long> _evict = new();
    private double _lastEvict;
    /// <summary>Host: idle zones are evicted after this many seconds (0 = never; <see cref="EvictIdle"/>).</summary>
    public double IdleZoneSeconds { get; set; } = 60;
    public long ZonesEvicted
    {
        get; private set;
    }

    private static void FreeLog(Zone z)
    {
        if (z.Log == null)
            return;
        for (int i = 0; i < z.Log.Length; i++)
        if (z.Log[i].Op != null)
        {
            ArrayPool<byte>.Shared.Return(z.Log[i].Op);
            z.Log[i] = default;
        }
        z.LogCount = 0;
        z.LogBytes = 0;
    }

    private bool _rejecting;
    private readonly List<long> _trim = new();
    private int _trimTick;
    private void TrimCache()
    {
        if (++_trimTick % 64 != 0 || _zones.Count <= MaxCachedZones)
            return;
        _trim.Clear();
        foreach (var (k, z) in _zones)
        if (!z.Subscribed && (z.Pending == null || z.Pending.Count == 0))
            _trim.Add(k);
        _trim.Sort((a, b) => _zones[a].LastUse.CompareTo(_zones[b].LastUse));
        int excess = _zones.Count - MaxCachedZones;
        for (int i = 0; i < _trim.Count && i < excess; i++)
            _zones.Remove(_trim[i]);
    }

    // ───────────────────────────── session events ─────────────────────────────

    private void OnJoined(NetPlayer p)
    {
        if (!Session.IsHost || p.IsLocal || _clients.ContainsKey(p.Id))
            return;
        _clients[p.Id] = new Client { Player = p };
        SendKeys(p);
    }

    /// <summary>Client: zones wanted before the join completed are asked for now (after NetZones re-sent its subscriptions).</summary>
    private void OnConnected()
    {
        if (Session.IsHost)
            return;
        foreach (var z in _zones.Values)
        if (z.Subscribed)
            Want(z, fresh: false);
    }

    private void OnClientSub(NetPlayer p, int zx, int zz, bool on)
    {
        if (!on && _clients.TryGetValue(p.Id, out var c))
            Unsubscribe(c, NetZones.Key(zx, zz));
    }

    private void OnLeft(NetPlayer p, NetDisconnectReason why)
    {
        if (!Session.IsHost || !_clients.Remove(p.Id, out var c))
            return;
        foreach (var z in _zones.Values)
        if (z.Subs?.Remove(p) == true)
            z.LastUse = Session.LocalTime;
    }

    private void OnEnded(NetDisconnectReason why, string? text)
    {
        if (Session.IsHost)
            return;
        foreach (var z in _zones.Values)
        {
            z.Subscribed = false;
            z.Awaiting = false;
            z.Synced = false;
            ClearBuf(z);
            if (z.Pending != null)
            {
                foreach (var p in z.Pending)
                    ArrayPool<byte>.Shared.Return(p.Op);
                z.Pending.Clear();
            }
            for (int i = 0; i < z.Spec.Length; i++)
                z.Spec[i] = null;
        }
        _pendingBySeq.Clear();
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
        if (Zones != null)
        {
            Zones.LocalSubscriptionChanged -= OnLocalSub;
            Zones.ClientSubscriptionChanged -= OnClientSub;
            Zones.CanOwn = null;
        }
        foreach (var z in _zones.Values)
            FreeLog(z);
    }
}

/// <summary>
/// [wyrdmark-netzones] Keeps a peer's <see cref="TerrainData"/> equal to the visible <see cref="NetTerrainSection"/>s of a
/// <see cref="NetRecords"/> section: remote ops write their points, rebuilds and resyncs rewrite the zone. The local player's own
/// strokes are applied by <see cref="TerrainData.Edit"/> first and shared with <see cref="Submit"/>.
/// <code>
/// var mirror = new NetTerrainMirror(records, "terrain.edit", terrainData);
/// int changed = terrainData.Edit(new TerrainEdit(x, z, 2.5, TerrainEditMode.Lower, 0.5f));   // the local dig (instant)
/// mirror.Submit(x, z, 2.5);                                                                  // shared, per zone touched
/// </code>
/// </summary>
public sealed class NetTerrainMirror : IDisposable
{
    private readonly NetRecords _records;
    private readonly string _section;
    private readonly TerrainData _terrain;
    private readonly NetRecordChanged _handler;
    private bool _submitting;
    public long PointsWritten
    {
        get; private set;
    }

    public NetTerrainMirror(NetRecords records, string section, TerrainData terrain)
    {
        _records = records;
        _section = section;
        _terrain = terrain;
        _handler = OnChanged;
        records.Changed += _handler;
    }

    /// <summary>Shares the local stroke around (x, z) of radius r: one op per zone touched, read from the terrain as it is now.</summary>
    public int Submit(double x, double z, double radius)
    {
        int x0 = (int)Math.Floor(x - radius - 1), x1 = (int)Math.Ceiling(x + radius + 1), z0 = (int)Math.Floor(z - radius - 1), z1 = (int)Math.Ceiling(z + radius + 1);
        float zs = _records.ZoneSize;
        int ax = (int)Math.Floor(x0 / zs), bx = (int)Math.Floor(x1 / zs), az = (int)Math.Floor(z0 / zs), bz = (int)Math.Floor(z1 / zs);
        int n = 0;
        _submitting = true;
        try
        {
            for (int zz = az; zz <= bz; zz++)
            for (int zx = ax; zx <= bx; zx++)
            {
                var w = NetWriter.Rent(4096);
                try
                {
                    if (!NetTerrainSection.OpFromTerrain(ref w, _terrain, zx, zz, zs, x0, z0, x1, z1))
                        continue;
                    if (_records.Submit(zx, zz, _section, w.WrittenSpan))
                        n++;
                }
                finally { w.Dispose(); }
            }
        }
        finally { _submitting = false; }
        return n;
    }

    private void OnChanged(in NetRecordChange c)
    {
        if (c.Section != _section || c.Visible is not NetTerrainSection s)
            return;
        if (_submitting && c.Speculative)
            return;   // our own stroke: the terrain already has it
        if (c.Rebuilt || c.Op.IsEmpty)
        {
            PointsWritten += s.ApplyTo(_terrain);
            return;
        }
        // the op's points only
        var r = new NetReader(c.Op);
        if (r.ReadByte() != NetTerrainSection.OSetPoints)
            return;
        int n = r.ReadVarCount(1 << 16);
        int size = (int)_records.ZoneSize, ox = c.Zx * size, oz = c.Zz * size;
        int x0 = int.MaxValue, z0 = int.MaxValue, x1 = int.MinValue, z1 = int.MinValue;
        for (int i = 0; i < n && !r.Failed; i++)
        {
            int li = (int)r.ReadVarUInt();
            r.ReadFloat();
            r.ReadUInt32();
            int x = ox + li % size, z = oz + li / size;
            if (x < x0)
                x0 = x;
            if (x > x1)
                x1 = x;
            if (z < z0)
                z0 = z;
            if (z > z1)
                z1 = z;
        }
        if (r.Failed || n == 0)
            return;
        PointsWritten += _terrain.Modify(new TerrainRect(x0, z0, x1, z1), (int x, int z, ref float delta, Span<byte> paint) =>
        {
            s.TryGetPoint(x - ox, z - oz, out float d, out uint rgba);
            bool ch = d != delta;
            delta = d;
            for (int k = 0; k < 4; k++)
            {
                byte v = (byte)(rgba >> (8 * k));
                if (paint[k] != v)
                {
                    paint[k] = v;
                    ch = true;
                }
            }
            return ch;
        });
    }

    public void Dispose() => _records.Changed -= _handler;
}
