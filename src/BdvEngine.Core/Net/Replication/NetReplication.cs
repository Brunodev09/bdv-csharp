// [net] NetReplication: replicated objects over a NetSession — spawn / despawn by relevancy, per-client delta snapshots in a
// byte budget (priority accumulators over an interest grid, built in parallel), interpolation, owned objects, prediction hooks.
// Shared part: configuration, kinds, messages, engine wiring. Host: NetReplication.Host.cs. Client: NetReplication.Client.cs.
using System.Numerics;

namespace BdvEngine.Net;

/// <summary>An owned object's state as its client proposes it (host side, for <see cref="NetReplication.ValidateOwned"/>).</summary>
public readonly ref struct NetOwnedUpdate
{
    public NetIdentity Identity
    {
        get;
    }
    public NetPlayer From
    {
        get;
    }
    /// <summary>The proposed words (the object's whole layout).</summary>
    public ReadOnlySpan<uint> Proposed
    {
        get;
    }
    /// <summary>The host's current words for it (the last accepted state).</summary>
    public ReadOnlySpan<uint> Current
    {
        get;
    }
    /// <summary>Seconds since the last accepted state.</summary>
    public double Dt
    {
        get;
    }

    internal NetOwnedUpdate(NetIdentity id, NetPlayer from, ReadOnlySpan<uint> proposed, ReadOnlySpan<uint> current, double dt)
    {
        Identity = id;
        From = from;
        Proposed = proposed;
        Current = current;
        Dt = dt;
    }

    /// <summary>The proposed position (needs a <see cref="NetTransformState"/>; else zero).</summary>
    public Vector3 ProposedPosition => Pos(Proposed);
    public Vector3 CurrentPosition => Pos(Current);

    private Vector3 Pos(ReadOnlySpan<uint> w)
    {
        var t = Identity.TransformState;
        if (t == null)
            return default;
        int o = Identity.OffsetOf(t);
        return t.DecodePosition(w.Slice(o, t.Layout.Count));
    }
}

/// <summary>Host side: accept (true) or veto (false) an owned object's proposed state. A veto keeps the host's state and
/// sends it back to the owner as a correction.</summary>
public delegate bool NetOwnedValidator(in NetOwnedUpdate update);

/// <summary>Client side, for a predicted object it owns: the host's authoritative state (the object's words) after the host
/// processed input <paramref name="inputAck"/>. Reset to it and replay the inputs after that one.</summary>
public delegate void NetReconcileHandler(NetIdentity obj, ReadOnlySpan<uint> authoritative, uint inputAck);

/// <summary>How the host runs the per-client snapshot builds (one job per client).</summary>
public enum NetBuildMode : byte
{
    Adaptive, Serial, Parallel
}

/// <summary>Host-side numbers for one client (<see cref="NetReplication.GetClientStats"/>).</summary>
public struct NetReplicationClientStats
{
    public NetPlayer Player;
    /// <summary>Objects relevant to (spawned on) the client.</summary>
    public int Relevant;
    /// <summary>Objects with changes waiting to be sent (beyond the budget this tick).</summary>
    public int Pending;
    public int SentLastTick;
    public int SnapshotBytesLastTick;
    public double SnapshotBytesPerSec;
    public double SpawnBytesPerSec;
    public long Spawns, Despawns, ObjectsSent, FullSends, Nacks;
    public long SnapshotBytes;
    public double Credit;
    public int Budget;
}

/// <summary>
/// [net] Replicated objects over a <see cref="NetSession"/>.
/// <code>
/// NetReplication.RegisterMessages(registry);                    // before the session starts (ids 8176…)
/// var repl = new NetReplication(session) { TickRate = 20, BytesPerSecondPerClient = 64 * 1024 };
/// repl.RegisterKind("villager", (in NetSpawnInfo i) => Villagers.MakeRemote(i), radius: 120);   // host and clients
/// repl.RegisterKind("priest", (in NetSpawnInfo i) => Priests.Make(i), alwaysRelevant: true);
/// repl.SpawnRoot = world.Scene.Root;                             // clients: where spawned objects go
/// repl.AttachToEngine();                                         // session Update at frame start; snapshots + Flush at frame end
///
/// // host
/// var v = new SimObject(world.NextId(), "villager");
/// v.AddComponent(new NetTransformState(rotation: NetTransformState.RotationMode.Yaw, velocity: true));
/// v.AddComponent(new NetAnimState());
/// repl.Spawn(v, "villager");                                     // replicated to every client it is relevant to
/// var priest = repl.Spawn(MakePriest(), "priest", owner: player, authority: NetAuthority.Owner);   // the client moves it
/// repl.ValidateOwned = (in NetOwnedUpdate u) => Vector3.Distance(u.CurrentPosition, u.ProposedPosition) &lt;= 12 * u.Dt + 0.5f;
/// </code>
/// See docs/native/net.md (Replication) for the model, the wire and the threading.
/// </summary>
public sealed partial class NetReplication : INetDeliveryListener, IDisposable
{
    public const ushort SpawnMsg = NetMessageRegistry.EngineIdBase + 0;
    public const ushort SnapMsg = NetMessageRegistry.EngineIdBase + 1;
    public const ushort AckMsg = NetMessageRegistry.EngineIdBase + 2;
    public const ushort NackMsg = NetMessageRegistry.EngineIdBase + 3;
    public const ushort OwnedMsg = NetMessageRegistry.EngineIdBase + 4;
    public const ushort CorrectMsg = NetMessageRegistry.EngineIdBase + 5;
    /// <summary>States kept per object and client (host: sent, client: received): the deepest baseline a delta can use.</summary>
    public const int History = 16;
    /// <summary>Most words an object's states may have together.</summary>
    public const int MaxWords = 64;

    /// <summary>Registers the replication's messages (raw ids from <see cref="NetMessageRegistry.EngineIdBase"/>) — on host and
    /// clients, before the session starts (the registry freezes then).</summary>
    public static void RegisterMessages(NetMessageRegistry reg)
    {
        if (reg.Find(SpawnMsg) != null)
            return;
        reg.RegisterRaw(SpawnMsg, "repl.spawn", NetChannel.ReliableOrdered);
        reg.RegisterRaw(SnapMsg, "repl.snapshot", NetChannel.Unreliable);
        reg.RegisterRaw(AckMsg, "repl.ack", NetChannel.Unreliable);
        reg.RegisterRaw(NackMsg, "repl.nack", NetChannel.ReliableUnordered);
        reg.RegisterRaw(OwnedMsg, "repl.owned", NetChannel.UnreliableSequenced);
        reg.RegisterRaw(CorrectMsg, "repl.correct", NetChannel.ReliableOrdered);
        reg.RegisterRaw(AuthMsg, "repl.authority", NetChannel.ReliableOrdered);   // [wyrdmark-netzones] hand-overs, entity inputs
    }

    public NetSession Session
    {
        get;
    }

    /// <summary>Snapshots (host) and owned-state / ack messages (clients) per second.</summary>
    public int TickRate { get; set; } = 20;
    /// <summary>Remote objects render this far behind the host's time (seconds).</summary>
    public double InterpolationDelay { get; set; } = 0.1;
    /// <summary>Longest extrapolation when the next state is late (seconds).</summary>
    public double MaxExtrapolation { get; set; } = 0.25;
    /// <summary>A new state farther than this (m) from where the object was heading snaps instead of blending.</summary>
    public float SnapDistance { get; set; } = 4f;
    /// <summary>Host: snapshot bytes per second per client (spawns count against it too).</summary>
    public int BytesPerSecondPerClient { get; set; } = 64 * 1024;
    /// <summary>The relevancy radius of kinds that set none (m).</summary>
    public float DefaultRadius { get; set; } = 150f;
    /// <summary>A relevant object leaves relevancy beyond radius × this (no flapping at the edge).</summary>
    public float RelevancyHysteresis { get; set; } = 1.15f;
    /// <summary>Host: the interest grid's cell size (m).</summary>
    public float CellSize
    {
        get => _grid.CellSize;
    }
    /// <summary>Clients: where spawned objects without a parent are added (e.g. <c>world.Scene.Root</c>).</summary>
    public SimObject? SpawnRoot
    {
        get; set;
    }
    /// <summary>Host: accept or veto owned objects' proposed states.</summary>
    public NetOwnedValidator? ValidateOwned
    {
        get; set;
    }
    /// <summary>Host: the last input processed for a player (echoed in its snapshots for prediction; <see cref="NetInputStream{T}.Bind"/>).</summary>
    public Func<NetPlayer, uint>? InputAckFor
    {
        get; set;
    }
    /// <summary>Client: predicted objects it owns get the host's state here instead of being interpolated.</summary>
    public NetReconcileHandler? Reconcile
    {
        get; set;
    }
    /// <summary>Host: a client's interest centre; default: its first owned object, else the origin.</summary>
    public Func<NetPlayer, Vector3?>? FocusOf
    {
        get; set;
    }
    /// <summary>Host: when a player leaves, the objects it owns despawn (default), else they pass to the host.</summary>
    public bool DespawnOwnedOnLeave { get; set; } = true;

    /// <summary>An object appeared on this peer (client: built by its kind's factory; host: <see cref="Spawn"/>).</summary>
    public event Action<NetIdentity>? Spawned;
    public event Action<NetIdentity>? Despawned;
    /// <summary>Client: the host vetoed the state of an object this client owns and sent its own (already applied).</summary>
    public event Action<NetIdentity>? Corrected;
    /// <summary>Host: an owned object's proposed state was vetoed.</summary>
    public event Action<NetIdentity, NetPlayer>? Vetoed;
    /// <summary>Client: the host reports a newer processed input (prediction).</summary>
    public event Action<uint>? InputAcked;
    public uint LastInputAck
    {
        get; private set;
    }

    private readonly Dictionary<string, NetKind> _kinds = new();
    private readonly NetStringCache _strings = new(256);
    private readonly uint[] _scratch = new uint[MaxWords];
    private bool _disposed;
    private Action? _engineEnd;
    private long _lastTick = long.MinValue;

    public NetReplication(NetSession session)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        if (session.Messages.Find(SpawnMsg) == null)
            throw new InvalidOperationException("net: call NetReplication.RegisterMessages(registry) before the session starts");
        if (session.DeliveryListener != null && session.DeliveryListener != this)
            throw new InvalidOperationException("net: the session already has a delivery listener");
        session.DeliveryListener = this;
        session.OnRaw(SpawnMsg, OnSpawnMsg);
        session.OnRaw(SnapMsg, OnSnapMsg);
        session.OnRaw(AckMsg, OnAckMsg);
        session.OnRaw(NackMsg, OnNackMsg);
        session.OnRaw(OwnedMsg, OnOwnedMsg);
        session.OnRaw(CorrectMsg, OnCorrectMsg);
        if (session.Messages.Find(AuthMsg) != null)
            session.OnRaw(AuthMsg, OnAuthMsg);   // [wyrdmark-netzones]
        session.PlayerJoined += OnPlayerJoined;
        session.PlayerLeft += OnPlayerLeft;
        session.Disconnected += OnSessionEnded;
        _buildBody = BuildChunk;
        _captureBody = CaptureChunk;
        foreach (var p in session.Players)
            OnPlayerJoined(p);
    }

    /// <summary>Registers a kind (host and clients, the same keys).</summary>
    public NetKind RegisterKind(string key, NetFactory factory, float radius = 0, float priority = 1, bool alwaysRelevant = false, Action<SimObject>? despawn = null,
        bool zoneGoverned = false, NetHitShape[]? hitShapes = null)   // [wyrdmark-netzones] zone authority, lag-compensated hit volumes
    {
        var k = new NetKind(key, factory) { Radius = radius, Priority = priority, AlwaysRelevant = alwaysRelevant, Despawn = despawn, ZoneGoverned = zoneGoverned, HitShapes = hitShapes };
        _kinds[key] = k;
        return k;
    }

    public NetKind? FindKind(string key) => _kinds.TryGetValue(key, out var k) ? k : null;
    public IEnumerable<NetKind> Kinds => _kinds.Values;

    /// <summary>Once per frame after the game's tick (host: snapshots at the tick rate; client: owned states, acks; both:
    /// interpolation). <see cref="AttachToEngine"/> calls it for you.</summary>
    public void Update()
    {
        if (_disposed || !Session.IsConnected)
            return;
        double now = Session.HostTime;
        long tick = (long)Math.Floor(now * TickRate);
        if (Session.IsHost)
        {
            if (tick > _lastTick)
            {
                _lastTick = tick;
                HostTick((int)tick, now);
            }
            HostPresent(now - InterpolationDelay);
        }
        else
        {
            if (tick > _lastTick)
            {
                _lastTick = tick;
                ClientTick((int)tick, now);
            }
            ClientPresent(AdvanceRenderClock(now));
        }
        if (_smoothing.Count > 0 || !double.IsNaN(_lastSmooth))
            TickSmoothing(now);   // [wyrdmark-netzones] hand-over offsets
    }

    /// <summary>[net] Runs the session from the engine (<see cref="NetSession.AttachToEngine"/>) and this replication at the
    /// end of each frame, before the session's Flush.</summary>
    public void AttachToEngine()
    {
        Session.AttachToEngine();
        if (_engineEnd != null)
            return;
        _engineEnd = Update;
        Session.EndOfFrame += _engineEnd;
    }

    public void DetachFromEngine()
    {
        if (_engineEnd == null)
            return;
        Session.EndOfFrame -= _engineEnd;
        _engineEnd = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        DetachFromEngine();
        _disposed = true;
        Session.PlayerJoined -= OnPlayerJoined;
        Session.PlayerLeft -= OnPlayerLeft;
        Session.Disconnected -= OnSessionEnded;
        if (Session.DeliveryListener == this)
            Session.DeliveryListener = null;
    }

    private void OnSessionEnded(NetDisconnectReason why, string? text)
    {
        if (Session.IsClient)
            ClientClear();
    }

    private void OnPlayerJoined(NetPlayer p)
    {
        if (Session.IsHost && !p.IsLocal)
            HostAddClient(p);
    }
    private void OnPlayerLeft(NetPlayer p, NetDisconnectReason why)
    {
        if (Session.IsHost)
            HostRemoveClient(p);
    }

    internal void OnIdentityUnloaded(NetIdentity id)
    {
        if (Session.IsHost && id.Slot >= 0)
            Despawn(id.Owner);
    }

    // INetDeliveryListener (host: snapshot parts carry tokens)
    public void OnDelivered(NetConnection c, uint token)
    {
        if (Session.IsHost)
            HostPartDelivered(c, token);
    }
    public void OnLost(NetConnection c, uint token)
    {
    }

    private static void DefaultDespawn(SimObject o)
    {
        o.Parent?.RemoveChild(o);
        if (o.IsLoaded)
            o.Unload();
    }

    private void SetupStates(NetIdentity id, bool authorityHere)
    {
        foreach (var s in id.StatesArr)
            if (s is NetTransformState t)
            {
                t.Repl = this;   // [wyrdmark-netzones]
                t.BaseDelay = InterpolationDelay;
                t.MaxExtraDelay = AdaptiveInterpolation ? MaxAdaptiveDelay : 0;
                t.AuthorityHere = authorityHere;
                t.MaxExtrapolation = MaxExtrapolation;
                t.SnapDistance = SnapDistance;
            }
    }

    /// <summary>Captures every state of an object into <paramref name="words"/> (its layout).</summary>
    private static void CaptureStates(NetIdentity id, Span<uint> words, double time)
    {
        var st = id.StatesArr;
        var off = id.Offsets;
        for (int i = 0; i < st.Length; i++)
        {
            var slice = words.Slice(off[i], st[i].Layout.Count);
            if (st[i] is NetTransformState t)
                t.CaptureAt(slice, time);
            else
                st[i].Capture(slice);
        }
    }

    private static void ApplyStates(NetIdentity id, ReadOnlySpan<uint> words, double time, bool snap)
    {
        var st = id.StatesArr;
        var off = id.Offsets;
        for (int i = 0; i < st.Length; i++)
            st[i].Apply(words.Slice(off[i], st[i].Layout.Count), time, snap);
    }
}
