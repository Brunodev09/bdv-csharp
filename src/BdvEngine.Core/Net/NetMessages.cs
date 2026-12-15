// [net] Typed messages: INetMessage (Write / Read), the registry (id ↔ type, default channel, protocol hash), the handler
// delegates and the allocation-free dispatchers. Players and connections.
using System.Text;

namespace BdvEngine.Net;

/// <summary>
/// [net] A network message: a struct (preferred: no allocation) or a class with a parameterless constructor.
/// <code>
/// public struct PriestMoved : INetMessage
/// {
///     public int Player; public Vector3 Pos; public Quaternion Rot;
///     public void Write(ref NetWriter w) { w.WriteVarUInt((uint)Player); w.WriteVector3(Pos, -512, 512, 18); w.WriteQuaternion(Rot); }
///     public void Read(ref NetReader r)  { Player = (int)r.ReadVarUInt(); Pos = r.ReadVector3(-512, 512, 18); Rot = r.ReadQuaternion(); }
/// }
/// registry.Register&lt;PriestMoved&gt;(1, NetChannel.UnreliableSequenced);
/// session.On&lt;PriestMoved&gt;((NetPlayer from, ref PriestMoved m) => Move(m.Player, m.Pos, m.Rot));
/// </code>
/// <para>Read must call the same reader methods in the same order as Write. Read runs on untrusted bytes: the reader never throws
/// (it fails and returns defaults), but a Read must validate counts it allocates from (<see cref="NetReader.ReadVarCount"/>).
/// A class message is read into one cached instance per session and type: a handler must not keep the reference.</para>
/// </summary>
public interface INetMessage
{
    void Write(ref NetWriter writer);
    void Read(ref NetReader reader);
}

/// <summary>A handler for a typed message; runs on the main thread inside <c>NetSession.Update</c> (or inside the send call for
/// a message sent to the local player).</summary>
public delegate void NetHandler<T>(NetPlayer from, ref T message);

/// <summary>A handler for a raw message id (the replication layer's snapshots, generated codecs): reads the body itself.</summary>
public delegate void NetRawHandler(NetPlayer from, ref NetReader reader);

/// <summary>
/// [net] The game's message table: each message type (or raw id) with its id (0..<see cref="MaxId"/>) and default channel.
/// Host and clients register the same table; its contents enter the protocol hash, so a client with another build is refused
/// (<see cref="NetDisconnectReason.WrongProtocol"/>). Frozen when a session starts. One registry can serve several sessions.
/// </summary>
public sealed class NetMessageRegistry
{
    public const int MaxId = 8191;
    /// <summary>Ids from here to <see cref="MaxId"/> are reserved for engine layers (replication: 8176…).</summary>
    public const int EngineIdBase = 8176;

    public sealed class Entry
    {
        public ushort Id
        {
            get; internal init;
        }
        public Type? Type
        {
            get; internal init;
        }
        public string Name { get; internal init; } = "";
        public NetChannel Channel
        {
            get; internal init;
        }
        public override string ToString() => $"{Id} {Name} ({Channel})";
    }

    private readonly Dictionary<Type, Entry> _byType = new();
    private readonly SortedDictionary<int, Entry> _byId = new();
    public bool Frozen
    {
        get; private set;
    }
    public IEnumerable<Entry> Entries => _byId.Values;
    public int Count => _byId.Count;

    public NetMessageRegistry Register<T>(ushort id, NetChannel channel = NetChannel.ReliableOrdered) where T : INetMessage, new()
    {
        Add(new Entry { Id = id, Type = typeof(T), Name = StableName(typeof(T)), Channel = channel });
        return this;
    }

    /// <summary>A raw id (no type): sent with <c>SendRaw</c>, handled with <c>OnRaw</c>.</summary>
    public NetMessageRegistry RegisterRaw(ushort id, string name, NetChannel channel = NetChannel.ReliableOrdered)
    {
        Add(new Entry { Id = id, Type = null, Name = "raw:" + name, Channel = channel });
        return this;
    }

    private void Add(Entry e)
    {
        if (Frozen)
            throw new InvalidOperationException("net: the message registry is frozen (a session using it has started)");
        if (e.Id > MaxId)
            throw new ArgumentOutOfRangeException(nameof(e.Id), $"message ids are 0..{MaxId}");
        if (_byId.TryGetValue(e.Id, out var old))
            throw new ArgumentException($"net: message id {e.Id} is taken by {old.Name}");
        if (e.Type != null && !_byType.TryAdd(e.Type, e))
            throw new ArgumentException($"net: {e.Name} is registered twice");
        _byId[e.Id] = e;
    }

    public Entry? Find(int id) => _byId.TryGetValue(id, out var e) ? e : null;
    public Entry? Find<T>() => _byType.TryGetValue(typeof(T), out var e) ? e : null;

    internal Entry Require<T>()
        => _byType.TryGetValue(typeof(T), out var e) ? e
           : throw new InvalidOperationException($"net: message {typeof(T).Name} is not registered (NetMessageRegistry.Register)");

    internal void Freeze() => Frozen = true;

    /// <summary>FNV-1a 64 over the engine net version, the config's wire settings and every entry (id, name, channel).</summary>
    public ulong ComputeHash(NetConfig cfg)
    {
        ulong h = 14695981039346656037UL;
        void Mix(ulong v)
        {
            for (int i = 0; i < 8; i++)
            {
                h ^= (byte)(v >> (i * 8));
                h *= 1099511628211UL;
            }
        }
        void MixS(string s)
        {
            foreach (byte b in Encoding.UTF8.GetBytes(s))
            {
                h ^= b;
                h *= 1099511628211UL;
            }
            Mix((ulong)s.Length);
        }
        MixS("bdvnet");
        Mix(NetSession.EngineNetVersion);
        Mix(cfg.ProtocolVersion);
        Mix((ulong)cfg.Mtu);
        Mix((ulong)cfg.ReliableWindow);
        Mix((ulong)cfg.MaxMessageSize);
        Mix((ulong)cfg.ChannelCount);
        foreach (var k in cfg.ExtraChannels)
            Mix((ulong)k);
        foreach (var e in _byId.Values)
        {
            Mix(e.Id);
            MixS(e.Name);
            Mix((ulong)e.Channel);
        }
        return h;
    }

    /// <summary>A name that is the same in every build of the game (no assembly versions): Namespace.Outer+Inner&lt;Args&gt;.</summary>
    internal static string StableName(Type t)
    {
        if (!t.IsGenericType)
            return t.FullName ?? t.Name;
        var def = t.GetGenericTypeDefinition();
        string n = def.FullName ?? def.Name;
        int tick = n.IndexOf('`');
        if (tick >= 0)
            n = n[..tick];
        return n + "<" + string.Join(",", t.GetGenericArguments().Select(StableName)) + ">";
    }
}

internal abstract class NetDispatch
{
    /// <summary>False: the message did not parse (dropped and counted).</summary>
    public abstract bool Invoke(NetPlayer from, ref NetReader r);
}

internal sealed class NetDispatch<T> : NetDispatch where T : INetMessage, new()
{
    public NetHandler<T>? Handler;
    private readonly T _template = new();

    public override bool Invoke(NetPlayer from, ref NetReader r)
    {
        T m = _template;          // struct: a fresh copy; class: the cached instance, refilled
        m.Read(ref r);
        if (r.Failed)
            return false;
        Handler?.Invoke(from, ref m);
        return true;
    }
}

internal sealed class NetRawDispatch : NetDispatch
{
    public NetRawHandler? Handler;
    public override bool Invoke(NetPlayer from, ref NetReader r)
    {
        Handler?.Invoke(from, ref r);
        return !r.Failed;
    }
}

/// <summary>A player in the session. The host is id 0; clients get increasing ids (never reused within a session).</summary>
public sealed class NetPlayer
{
    internal NetPlayer(int id, string name, bool isHost, bool isLocal)
    {
        Id = id;
        Name = name;
        IsHost = isHost;
        IsLocal = isLocal;
    }

    public int Id
    {
        get;
    }
    public string Name
    {
        get; internal set;
    }
    public bool IsHost
    {
        get;
    }
    /// <summary>The dedicated server's own identity (player 0 of a <see cref="NetSession.Dedicated"/> session): the host the messages
    /// go to, not a person — a game gives it no avatar. Never raised in <see cref="NetSession.PlayerJoined"/>.</summary>
    public bool IsServer
    {
        get; internal set;
    }
    /// <summary>This process's own player.</summary>
    public bool IsLocal
    {
        get;
    }
    /// <summary>False once the player has left.</summary>
    public bool IsConnected { get; internal set; } = true;
    /// <summary>Host side: the client's connection. Client side: set on the host player only (the connection to the host).</summary>
    public NetConnection? Connection
    {
        get; internal set;
    }
    /// <summary>Game data (the priest entity, a profile).</summary>
    public object? Tag
    {
        get; set;
    }
    /// <summary>The link statistics to this player (default when local or not directly connected).</summary>
    public NetStats Stats => Connection?.Stats ?? default;

    public override string ToString() => $"#{Id} {Name}{(IsHost ? " (host)" : "")}{(IsLocal ? " (local)" : "")}";
}

/// <summary>[net] Delivery reports for tracked unreliable messages (<see cref="NetSession.SendRawTracked"/>); main thread.
/// A message can be reported lost and later delivered (its ack came late): delivered is the truth.</summary>
public interface INetDeliveryListener
{
    void OnDelivered(NetConnection connection, uint token);
    void OnLost(NetConnection connection, uint token);
}

/// <summary>A join the host is about to accept (<c>NetSession.ApproveJoin</c>).</summary>
public readonly record struct NetJoinRequest(string Name, NetAddress Address);

/// <summary>[net] One peer link: the host has one per client, a client one to the host. Main thread only.</summary>
public sealed class NetConnection
{
    internal NetStats _stats;
    internal NetLink Link = null!;
    internal double LastPingSent;
    internal bool Faulted;

    internal NetConnection(NetSession session, NetAddress address, double now)
    {
        Session = session;
        Address = address;
        CreatedTime = now;
        LastReceiveTime = now;
        LastPingSent = now;
    }

    public NetSession Session
    {
        get;
    }
    public NetAddress Address
    {
        get;
    }
    public NetConnectionState State
    {
        get; internal set;
    }
    public NetPlayer? Player
    {
        get; internal set;
    }
    public NetDisconnectReason DisconnectReason
    {
        get; internal set;
    }
    public string? DisconnectMessage
    {
        get; internal set;
    }
    public double CreatedTime
    {
        get;
    }
    public double ConnectedTime
    {
        get; internal set;
    }
    public double LastReceiveTime
    {
        get; internal set;
    }
    /// <summary>The last ping round trip (seconds), from the session's own ping / pong (clock sync).</summary>
    public double PingRtt
    {
        get; internal set;
    }

    /// <summary>A copy of the link statistics (RTT, jitter, loss, rates, resends …).</summary>
    public NetStats Stats
    {
        get
        {
            var s = _stats;
            s.ReliablePendingBytes = Link.PendingReliableBytes;
            return s;
        }
    }

    /// <summary>Reliable bytes queued and not yet acknowledged: a game can hold back bulk sends while this is high.</summary>
    public long ReliablePendingBytes => Link.PendingReliableBytes;

    /// <summary>Tracked unreliable messages report their delivery (raw-datagram transports; false over a message transport).</summary>
    public bool TracksDelivery => Link.TracksDelivery;

    /// <summary>Smoothed round trip in seconds (0 before the first sample).</summary>
    public double RttSeconds => Link.RttSeconds;

    internal void Deliver(int channel, ReadOnlySpan<byte> payload)
    {
        _stats.MessagesIn++;
        Session.OnMessage(this, channel, payload);
    }

    internal void Fault()
    {
        Faulted = true;
        _stats.Malformed++;
    }

    public override string ToString() => $"{Address} {State}{(Player != null ? " " + Player : "")}";
}
