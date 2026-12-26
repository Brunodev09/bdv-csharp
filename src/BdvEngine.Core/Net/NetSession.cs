// [net] NetSession: host / client roles, handshake, players, typed messages and RPC helpers, clock sync, timeouts, LAN
// advertising. Everything runs on the main thread inside Update() / Flush() and the send calls.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace BdvEngine.Net;

/// <summary>
/// [net] A multiplayer session over any transport: a listen-server host (plays too, player 0) or a client.
/// <code>
/// var reg = new NetMessageRegistry().Register&lt;PriestMoved&gt;(1, NetChannel.UnreliableSequenced).Register&lt;WorldState&gt;(2);
/// var cfg = new NetConfig { GameId = "malleus", GameVersion = "0.9", MaxPlayers = 4 };
///
/// var host = new NetSession(UdpTransport.Bind(7777), reg, cfg);
/// host.PlayerJoined += p => { if (!p.IsLocal) host.Send(p, world.Snapshot()); };   // 4 MB is fine: fragmented
/// host.StartHost("Konrad");
/// host.AdvertiseOnLan();
///
/// var client = new NetSession(UdpTransport.Bind(), reg, cfg);
/// client.On&lt;WorldState&gt;((NetPlayer from, ref WorldState w) => world.Apply(w));
/// client.Disconnected += (why, text) => Menu.Show(why, text);
/// client.Connect(NetAddress.Parse("192.168.1.20:7777"), "Matthias");
///
/// // every frame, main thread, before the game's systems (drain, dispatch, timers, then send):
/// session.Update();
/// ... game sends: session.SendToHost(in move), session.SendToAll(in doorOpened) ...
/// session.Flush();      // optional at the end of the frame: sends this frame's messages now instead of next Update
/// </code>
/// <para><b>Threading.</b> Main thread only. <see cref="Update"/> drains the transport's receive queue, dispatches every
/// message to its handler and fires the events (all on the calling thread), runs keepalives, timeouts and clock sync, and
/// flushes: each connection batches this frame's messages into as few packets as fit the MTU. Nothing blocks.</para>
/// <para><b>Players.</b> <see cref="PlayerJoined"/> fires for every player, the local one included: on the host for itself at
/// <see cref="StartHost"/> and for each client that joins; on a client for everyone already there (the host first, itself
/// last) right after <see cref="Connected"/>, then for later joiners. <see cref="PlayerLeft"/> fires when one leaves.
/// A client whose session ends gets <see cref="Disconnected"/> (with the reason: refused join, timeout, kicked, host closed).</para>
/// <para><b>Sending.</b> <see cref="Send{T}"/> (host → one client, or anyone → the host player), <see cref="SendToAll{T}"/>
/// (host → every client, optionally itself), <see cref="SendToHost{T}"/> (client → host; on the host it runs the host's own
/// handler, so game code is the same on both). A message to the local player is dispatched at once, through the same
/// Write/Read, so handlers see identical data. The raw variants carry a body written by the caller.</para>
/// <para><b>Time.</b> <see cref="HostTime"/> is the host's session clock (seconds since StartHost); a client estimates it from
/// ping / pong (the lowest-RTT of the last 16 samples, smoothed). <see cref="HostTick"/> = floor(HostTime × TickRate).</para>
/// </summary>
public sealed partial class NetSession : IDisposable
{
    internal const int SystemIdCount = 16;
    internal const byte SysHello = 0, SysWelcome = 1, SysJoined = 2, SysLeft = 3, SysPing = 4, SysPong = 5, SysReject = 6, SysDisconnect = 7;
    internal const uint HelloMagic = 0x4E564442;   // "BDVN"
    /// <summary>The engine's wire version (packet layout, handshake). Part of the protocol hash.</summary>
    public const byte EngineNetVersion = 2;   // (2: the Welcome says whether the host is a dedicated server)

    private ITransport? _dgram;   // (sealed by SealTransport when it crosses a network)
    private readonly IMessageTransport? _msgT;
    private readonly Dictionary<NetAddress, NetConnection> _byAddr = new();
    private readonly List<NetConnection> _conns = new();
    private readonly List<NetPlayer> _players = new();
    private NetDispatch?[] _handlers = new NetDispatch?[64];
    private ulong _protocolHash;
    private byte[]? _passwordHash;
    private int _nextPlayerId = 1;
    private double _now, _start;
    private bool _dirty;
    private LanResponder? _lan;
    private int _handlerErrors;

    // client clock sync
    private double _clockOffset;
    private bool _clockSynced;
    private readonly (double Offset, double Rtt)[] _clockSamples = new (double, double)[16];
    private int _clockCount, _clockNext;
    private int _hostTickRate;

    // client: messages that arrived before the Welcome (another channel overtook it)
    private byte[] _early = Array.Empty<byte>();
    private int _earlyLen;
    private readonly List<(int Ch, int Off, int Len)> _earlyMsgs = new();

    private static readonly double s_tick = 1.0 / Stopwatch.Frequency;
    private static double RealClock() => Stopwatch.GetTimestamp() * s_tick;

    public NetSession(INetTransport transport, NetMessageRegistry? messages = null, NetConfig? config = null)
    {
        Transport = transport ?? throw new ArgumentNullException(nameof(transport));
        Messages = messages ?? new NetMessageRegistry();
        Config = config ?? new NetConfig();
        _msgT = transport as IMessageTransport;
        _dgram = _msgT == null ? transport as ITransport : null;
        if (_dgram == null && _msgT == null)
            throw new ArgumentException("net: the transport must be an ITransport or an IMessageTransport");
    }

    public INetTransport Transport
    {
        get;
    }
    public NetMessageRegistry Messages
    {
        get;
    }
    public NetConfig Config
    {
        get;
    }
    /// <summary>Seconds (default: a Stopwatch). A test on simulated time sets its own clock before starting.</summary>
    public Func<double> Clock { get; set; } = RealClock;

    public NetRole Role
    {
        get; private set;
    }
    public NetSessionState State
    {
        get; private set;
    }
    public bool IsHost => Role == NetRole.Host;
    public bool IsClient => Role == NetRole.Client;
    /// <summary>Host: hosting. Client: joined (Welcome received).</summary>
    public bool IsConnected => State == NetSessionState.Connected;
    public NetDisconnectReason DisconnectReason
    {
        get; private set;
    }
    public string? DisconnectMessage
    {
        get; private set;
    }

    public NetPlayer? LocalPlayer
    {
        get; private set;
    }
    public NetPlayer? HostPlayer
    {
        get; private set;
    }
    /// <summary>A dedicated server's session (<see cref="StartServer"/>; on a client, from the Welcome): player 0 is the server itself
    /// (<see cref="NetPlayer.IsServer"/>), no one plays there. <see cref="People"/> are the players who play.</summary>
    public bool Dedicated
    {
        get; private set;
    }
    /// <summary>The players who play: <see cref="Players"/> without a dedicated server's own identity.</summary>
    public IEnumerable<NetPlayer> People
    {
        get
        {
            foreach (var p in _players)
                if (!p.IsServer)
                    yield return p;
        }
    }
    /// <summary>How many play (a dedicated server's own identity not counted).</summary>
    public int PeopleCount => _players.Count - (Dedicated ? 1 : 0);
    /// <summary>Everyone in the session, the local player included (host first).</summary>
    public IReadOnlyList<NetPlayer> Players => _players;
    /// <summary>Host: the live client connections. Client: the host connection (while it lasts).</summary>
    public IReadOnlyList<NetConnection> Connections => _conns;
    /// <summary>Client: the connection to the host.</summary>
    public NetConnection? HostConnection
    {
        get; private set;
    }
    /// <summary>The session name (host: <see cref="NetConfig.SessionName"/>; client: the host's, from the Welcome).</summary>
    public string SessionName { get; private set; } = "";
    public ulong ProtocolHash => _protocolHash;

    /// <summary>Host: decides a join after the built-in checks; return a refusal text to refuse
    /// (<see cref="NetDisconnectReason.Refused"/>), null to accept.</summary>
    public Func<NetJoinRequest, string?>? ApproveJoin
    {
        get; set;
    }

    public event Action? Connected;
    public event Action<NetDisconnectReason, string?>? Disconnected;
    public event Action<NetPlayer>? PlayerJoined;
    public event Action<NetPlayer, NetDisconnectReason>? PlayerLeft;
    /// <summary>Host: a join was refused (address, reason).</summary>
    public event Action<NetAddress, NetDisconnectReason>? JoinRejected;
    /// <summary>A handler threw (message name, exception). Without a subscriber the first ten go to stderr.</summary>
    public event Action<string, Exception>? HandlerError;

    /// <summary>Receives the fate of tracked unreliable messages (<see cref="SendRawTracked"/>): delivered when the packet that
    /// carried it is acknowledged, lost when it never was (or the bandwidth cap dropped it). One listener per session (the
    /// replication layer). Only raw-datagram links track (<see cref="NetConnection.TracksDelivery"/>); over a message transport
    /// the layer above acknowledges explicitly.</summary>
    public INetDeliveryListener? DeliveryListener
    {
        get; set;
    }

    /// <summary>[net] With <see cref="AttachToEngine"/>: raised at the end of the engine frame, after the game's tick and before
    /// <see cref="Flush"/> (the replication layer builds its snapshots here).</summary>
    public event Action? EndOfFrame;

    // session-wide counters (per-connection ones are in NetConnection.Stats)
    public long DatagramsIn
    {
        get; private set;
    }
    public long MalformedDatagrams
    {
        get; private set;
    }
    public long UnknownDatagrams
    {
        get; private set;
    }
    public long MalformedMessages
    {
        get; private set;
    }
    public long UnhandledMessages
    {
        get; private set;
    }
    public long JoinsRejected
    {
        get; private set;
    }

    /// <summary>The session clock at the last Update, seconds since the session started.</summary>
    public double LocalTime => _now - _start;
    /// <summary>The host's session time: exact on the host, estimated on a client (see the class notes).</summary>
    public double HostTime => IsHost ? _now - _start : _now + _clockOffset;
    public int TickRate => IsHost ? Config.TickRate : (_hostTickRate > 0 ? _hostTickRate : Config.TickRate);
    /// <summary>The host's tick: floor(HostTime × TickRate).</summary>
    public long HostTick => (long)Math.Floor(HostTime * TickRate);
    /// <summary>Client: whether at least one clock sample came in after the Welcome.</summary>
    public bool ClockSynced => IsHost || _clockSynced;
    /// <summary>Client: the estimate's offset (host time − local clock), seconds.</summary>
    public double ClockOffset => _clockOffset;

    // ── lifecycle ──

    private void Begin(NetRole role)
    {
        if (Role != NetRole.None)
            throw new InvalidOperationException("net: a session is started once (make a new NetSession)");
        Config.Validate();
        Messages.Freeze();
        _protocolHash = Messages.ComputeHash(Config);
        _now = Clock();
        _start = _now;
        SealTransport(role);
        Role = role;
    }

    /// <summary>Starts hosting; the host is player 0. Fires <see cref="Connected"/> and <see cref="PlayerJoined"/> for the host.</summary>
    public NetPlayer StartHost(string playerName)
    {
        Begin(NetRole.Host);
        _passwordHash = Config.Password != null ? PasswordHash(Config.GameId, Config.Password) : null;
        State = NetSessionState.Connected;
        SessionName = Config.SessionName;
        var p = new NetPlayer(0, CleanName(playerName, 0), isHost: true, isLocal: true);
        LocalPlayer = p;
        HostPlayer = p;
        _players.Add(p);
        RaiseConnected();
        RaiseJoined(p);
        return p;
    }

    /// <summary>Starts a dedicated server: hosting with no one playing here. Player 0 is the server's own identity (the host every
    /// client sends to; <see cref="NetPlayer.IsServer"/>, no <see cref="PlayerJoined"/> for it); <see cref="NetConfig.MaxPlayers"/>
    /// counts the clients only. Fires <see cref="Connected"/>.</summary>
    public NetPlayer StartServer(string serverName)
    {
        Begin(NetRole.Host);
        Dedicated = true;
        _passwordHash = Config.Password != null ? PasswordHash(Config.GameId, Config.Password) : null;
        State = NetSessionState.Connected;
        SessionName = Config.SessionName;
        var p = new NetPlayer(0, CleanName(serverName, 0), isHost: true, isLocal: true) { IsServer = true };
        LocalPlayer = p;
        HostPlayer = p;
        _players.Add(p);
        RaiseConnected();
        return p;
    }

    /// <summary>Starts joining a host (asynchronous: <see cref="Connected"/> or <see cref="Disconnected"/> follows).</summary>
    public void Connect(NetAddress host, string playerName, string? password = null)
    {
        Begin(NetRole.Client);
        State = NetSessionState.Connecting;
        uint salt = (uint)Random.Shared.Next(1, int.MaxValue) ^ ((uint)Random.Shared.Next() << 1);
        if (salt == 0)
            salt = 1;
        var c = CreateConnection(host, salt);
        HostConnection = c;
        _msgT?.Connect(host);
        var w = NetWriter.Rent(512);
        try
        {
            w.WriteVarUInt(SysHello);
            w.WriteUInt32(HelloMagic);
            w.WriteByte(EngineNetVersion);
            w.WriteUInt64(_protocolHash);
            w.WriteString(Config.GameId);
            w.WriteString(Config.GameVersion);
            w.WriteString(playerName.Length > 64 ? playerName[..64] : playerName);
            w.WriteBool(password != null);
            if (password != null)
                w.WriteRaw(PasswordHash(Config.GameId, password));
            c.Link.Enqueue((int)NetChannel.ReliableOrdered, w.WrittenSpan);
        }
        finally { w.Dispose(); }
        FlushConnections(_now);
    }

    /// <summary>Host: closes the session (every client gets <see cref="NetDisconnectReason.HostClosed"/>). Client: leaves.</summary>
    public void Disconnect()
    {
        if (Role == NetRole.None || State == NetSessionState.Disconnected)
            return;
        if (IsHost)
        {
            for (int i = 0; i < _conns.Count; i++)
            {
                var c = _conns[i];
                if (c.State != NetConnectionState.Disconnected)
                    Close(c, NetDisconnectReason.HostClosed, null, notify: true, remoteReason: NetDisconnectReason.HostClosed);
            }
            State = NetSessionState.Disconnected;
            DisconnectReason = NetDisconnectReason.Requested;
            RaiseDisconnected(NetDisconnectReason.Requested, null);
        }
        else
        {
            var hc = HostConnection;
            if (hc != null && hc.State != NetConnectionState.Disconnected)
                hc.Link.SendClose(false, NetDisconnectReason.Left, null);
            EndClient(NetDisconnectReason.Requested, null);
        }
        _msgT?.Flush();
        Compact();
    }

    /// <summary>Host: removes a player (it gets <see cref="NetDisconnectReason.Kicked"/> and the text).</summary>
    public void Kick(NetPlayer player, string? reason = null)
    {
        if (!IsHost)
            throw new InvalidOperationException("net: only the host kicks");
        var c = player.Connection;
        if (c != null && c.State != NetConnectionState.Disconnected)
            Close(c, NetDisconnectReason.Kicked, reason, notify: true, remoteReason: NetDisconnectReason.Kicked);
    }

    /// <summary>Host: answers LAN discovery probes (<see cref="LanDiscovery"/>) on <paramref name="discoveryPort"/> until the
    /// session ends. IP transports only.</summary>
    public LanResponder AdvertiseOnLan(int discoveryPort = LanDiscovery.DefaultPort)
    {
        if (!Transport.LocalAddress.IsIP)
            throw new InvalidOperationException("net: LAN discovery needs an IP transport");
        _lan?.Dispose();
        _lan = new LanResponder(discoveryPort);
        return _lan;
    }

    public void Dispose()
    {
        DetachFromEngine();
        Disconnect();
        _lan?.Dispose();
        _lan = null;
        foreach (var c in _conns)
            c.Link.Dispose();
        _conns.Clear();
        _sealed?.ForgetAll();
    }

    // ── frame ──

    /// <summary>Once per frame on the main thread: receive and dispatch, keepalives / timeouts / clock sync, then send.</summary>
    public void Update()
    {
        double now = Clock();
        _now = now;
        if (Role == NetRole.None)
            return;
        if (_dgram != null)
            ReceiveDatagrams(now);
        else
            ReceiveMessages(now);
        Timers(now);
        if (_lan != null && IsHost && State == NetSessionState.Connected)
            _lan.Poll(Config.GameId, Config.SessionName, LocalPlayer?.Name ?? "", PeopleCount, Config.MaxPlayers,
                Transport.LocalAddress.Port, Config.GameVersion, Config.Password != null);
        FlushConnections(now);
        if (_dirty)
            Compact();
    }

    /// <summary>Sends what was queued since the last Update / Flush (call at the end of the frame to save a frame of latency).</summary>
    public void Flush()
    {
        _now = Clock();
        if (Role == NetRole.None)
            return;
        FlushConnections(_now);
        if (_dirty)
            Compact();
    }

    private void FlushConnections(double now)
    {
        for (int i = 0; i < _conns.Count; i++)
        {
            var c = _conns[i];
            if (c.State != NetConnectionState.Disconnected)
                c.Link.Flush(now);
        }
        _msgT?.Flush();
    }

    private void Compact()
    {
        _dirty = false;
        for (int i = _conns.Count - 1; i >= 0; i--)
        {
            var c = _conns[i];
            if (c.State != NetConnectionState.Disconnected)
                continue;
            c.Link.Dispose();
            _conns.RemoveAt(i);
        }
    }

    private NetConnection CreateConnection(NetAddress addr, uint salt)
    {
        var c = new NetConnection(this, addr, _now) { State = NetConnectionState.Connecting };
        c.Link = _msgT != null ? new MessageLink(c, _msgT, Config) : new PacketLink(c, _dgram!, Config, salt);
        _byAddr[addr] = c;
        _conns.Add(c);
        return c;
    }

    private void ReceiveDatagrams(double now)
    {
        while (_dgram!.TryReceive(out var from, out var d))
        {
            DatagramsIn++;
            if (d.Length < 5)
            {
                MalformedDatagrams++;
                continue;
            }
            if (_byAddr.TryGetValue(from, out var c))
            {
                var link = (PacketLink)c.Link;
                if (PacketLink.SaltOf(d) == link.Salt)
                {
                    link.OnDatagram(d, now);
                    continue;
                }
                // another salt from a known address: a restarted client's fresh Hello replaces the old connection
                if (!(IsHost && PacketLink.LooksLikeHello(d, Config)))
                {
                    UnknownDatagrams++;
                    continue;
                }
                Close(c, NetDisconnectReason.Replaced, null, notify: false);
            }
            if (IsHost && State == NetSessionState.Connected && PacketLink.LooksLikeHello(d, Config))
            {
                var nc = CreateConnection(from, PacketLink.SaltOf(d));
                ((PacketLink)nc.Link).OnDatagram(d, now);
                if (nc.State == NetConnectionState.Connecting)
                    Discard(nc);   // the Hello did not parse
                continue;
            }
            UnknownDatagrams++;
        }
    }

    private void ReceiveMessages(double now)
    {
        while (_msgT!.TryReceive(out var from, out int ch, out var m))
        {
            DatagramsIn++;
            if (_byAddr.TryGetValue(from, out var c))
            {
                ((MessageLink)c.Link).OnMessage(ch, m, now);
                continue;
            }
            if (IsHost && State == NetSessionState.Connected && MessageLink.LooksLikeHello(ch, m))
            {
                var nc = CreateConnection(from, 0);
                ((MessageLink)nc.Link).OnMessage(ch, m, now);
                if (nc.State == NetConnectionState.Connecting)
                {
                    Discard(nc);
                    _msgT.Disconnect(from);
                }
                continue;
            }
            UnknownDatagrams++;
        }
        while (_msgT.TryPollEvent(out var peer, out var ev))
        {
            if (ev == NetTransportEvent.Disconnected && _byAddr.TryGetValue(peer, out var c))
                Close(c, NetDisconnectReason.TransportClosed, null, notify: false);
        }
    }

    private void Timers(double now)
    {
        for (int i = 0; i < _conns.Count; i++)
        {
            var c = _conns[i];
            if (c.State == NetConnectionState.Disconnected)
                continue;
            if (c.Faulted)
            {
                Close(c, NetDisconnectReason.Malformed, null, notify: true, remoteReason: NetDisconnectReason.Malformed);
                continue;
            }
            if (c.State == NetConnectionState.Connecting)
            {
                if (now - c.CreatedTime > Config.HandshakeTimeoutSeconds)
                {
                    if (IsClient)
                        EndClient(NetDisconnectReason.HandshakeTimeout, null);
                    else
                        Discard(c);
                }
                continue;
            }
            if (now - c.LastReceiveTime > Config.TimeoutSeconds)
            {
                Close(c, NetDisconnectReason.Timeout, null, notify: false);
                continue;
            }
            if (now - c.LastPingSent >= Config.PingInterval)
                SendPing(c, now);
        }
    }

    // ── closing ──

    private void Close(NetConnection c, NetDisconnectReason reason, string? text, bool notify, NetDisconnectReason remoteReason = NetDisconnectReason.None)
    {
        if (c.State == NetConnectionState.Disconnected)
            return;
        bool wasConnected = c.State == NetConnectionState.Connected;
        if (notify)
            c.Link.SendClose(false, remoteReason, text);
        c.State = NetConnectionState.Disconnected;
        c.DisconnectReason = reason;
        c.DisconnectMessage = text;
        if (_byAddr.TryGetValue(c.Address, out var cur) && cur == c)
            _byAddr.Remove(c.Address);
        _dirty = true;
        if (IsHost)
        {
            var p = c.Player;
            if (p != null && wasConnected && _players.Remove(p))
            {
                p.IsConnected = false;
                Span<byte> b = stackalloc byte[16];
                var w = new NetWriter(b);
                w.WriteVarUInt(SysLeft);
                w.WriteVarUInt((ulong)p.Id);
                w.WriteByte((byte)reason);
                var msg = w.WrittenSpan;
                for (int i = 0; i < _conns.Count; i++)
                {
                    var o = _conns[i];
                    if (o != c && o.State == NetConnectionState.Connected)
                        o.Link.Enqueue((int)NetChannel.ReliableOrdered, msg);
                }
                RaiseLeft(p, reason);
            }
        }
        else if (c == HostConnection)
            EndClient(reason, text);
    }

    /// <summary>Drops a connection that never joined (refused, unparsable Hello, handshake timeout) without events.</summary>
    private void Discard(NetConnection c)
    {
        if (c.State == NetConnectionState.Disconnected)
            return;
        c.State = NetConnectionState.Disconnected;
        if (_byAddr.TryGetValue(c.Address, out var cur) && cur == c)
            _byAddr.Remove(c.Address);
        _dirty = true;
    }

    private void EndClient(NetDisconnectReason reason, string? text)
    {
        if (State == NetSessionState.Disconnected)
            return;
        var hc = HostConnection;
        if (hc != null && hc.State != NetConnectionState.Disconnected)
        {
            hc.State = NetConnectionState.Disconnected;
            hc.DisconnectReason = reason;
            hc.DisconnectMessage = text;
            if (_byAddr.TryGetValue(hc.Address, out var cur) && cur == hc)
                _byAddr.Remove(hc.Address);
            _dirty = true;
            _msgT?.Disconnect(hc.Address);
        }
        State = NetSessionState.Disconnected;
        DisconnectReason = reason;
        DisconnectMessage = text;
        foreach (var p in _players)
            p.IsConnected = false;
        RaiseDisconnected(reason, text);
    }

    internal void OnRemoteClose(NetConnection c, bool isReject, NetDisconnectReason reason, string? text)
    {
        if ((uint)reason > (uint)NetDisconnectReason.Replaced)
            reason = NetDisconnectReason.None;
        if (IsClient && c == HostConnection)
        {
            if (isReject && c.State != NetConnectionState.Connecting)
                return;   // a stale refusal
            EndClient(reason, text);
        }
        else if (IsHost && !isReject)
            Close(c, NetDisconnectReason.Left, text, notify: false);
    }

    // ── receiving messages ──

    internal void OnMessage(NetConnection c, int ch, ReadOnlySpan<byte> payload)
    {
        var r = new NetReader(payload);
        ulong wid = r.ReadVarUInt();
        if (r.Failed)
        {
            c._stats.Malformed++;
            MalformedMessages++;
            return;
        }
        if (wid < SystemIdCount)
        {
            OnSystem(c, (int)wid, ch, ref r);
            return;
        }
        if (c.State != NetConnectionState.Connected)
        {
            if (IsClient && c.State == NetConnectionState.Connecting)
                HoldEarly(ch, payload);
            return;
        }
        if (wid - SystemIdCount > NetMessageRegistry.MaxId)
        {
            c._stats.Malformed++;
            MalformedMessages++;
            return;
        }
        Dispatch(c.Player!, (int)(wid - SystemIdCount), ref r, c);
    }

    private void Dispatch(NetPlayer from, int id, ref NetReader r, NetConnection? c)
    {
        var d = (uint)id < (uint)_handlers.Length ? _handlers[id] : null;
        if (d == null)
        {
            UnhandledMessages++;
            if (c != null)
                c._stats.Unhandled++;
            return;
        }
        bool ok;
        try
        {
            ok = d.Invoke(from, ref r);
        }
        catch (Exception e) { ok = true; ReportHandlerError(id, e); }
        if (!ok)
        {
            MalformedMessages++;
            if (c != null)
                c._stats.Malformed++;
        }
    }

    private void ReportHandlerError(int id, Exception e) => ReportHandlerError(Messages.Find(id)?.Name ?? $"#{id}", e);
    private void ReportHandlerError(string name, Exception e)
    {
        if (HandlerError != null)
        {
            try
            {
                HandlerError(name, e);
            }
            catch { }
            return;
        }
        if (_handlerErrors++ < 10)
            Console.Error.WriteLine($"[net] handler for {name} threw: {e}");
    }

    // 2026-11-17 (a dedicated server died of a game's PlayerJoined handler): the session's events are raised one subscriber at a
    // time, each guarded like a message handler — a subscriber that throws is reported (HandlerError) and the others still hear
    // it; the session's own work (the join, the leave) is never cut short by the game's code. (Joins and leaves are rare: the
    // invocation list is not worth caching.)
    private void RaiseConnected()
    {
        if (Connected is not { } ev)
            return;
        foreach (var d in ev.GetInvocationList())
            try
            {
                ((Action)d)();
            }
            catch (Exception e) { ReportHandlerError("event Connected", e); }
    }
    private void RaiseDisconnected(NetDisconnectReason r, string? text)
    {
        if (Disconnected is not { } ev)
            return;
        foreach (var d in ev.GetInvocationList())
            try
            {
                ((Action<NetDisconnectReason, string?>)d)(r, text);
            }
            catch (Exception e) { ReportHandlerError("event Disconnected", e); }
    }
    private void RaiseJoined(NetPlayer p)
    {
        if (PlayerJoined is not { } ev)
            return;
        foreach (var d in ev.GetInvocationList())
            try
            {
                ((Action<NetPlayer>)d)(p);
            }
            catch (Exception e) { ReportHandlerError("event PlayerJoined", e); }
    }
    private void RaiseLeft(NetPlayer p, NetDisconnectReason r)
    {
        if (PlayerLeft is not { } ev)
            return;
        foreach (var d in ev.GetInvocationList())
            try
            {
                ((Action<NetPlayer, NetDisconnectReason>)d)(p, r);
            }
            catch (Exception e) { ReportHandlerError("event PlayerLeft", e); }
    }
    private void RaiseRejected(NetAddress a, NetDisconnectReason why)
    {
        if (JoinRejected is not { } ev)
            return;
        foreach (var d in ev.GetInvocationList())
            try
            {
                ((Action<NetAddress, NetDisconnectReason>)d)(a, why);
            }
            catch (Exception e) { ReportHandlerError("event JoinRejected", e); }
    }

    private void HoldEarly(int ch, ReadOnlySpan<byte> payload)
    {
        if (_earlyLen + payload.Length > _early.Length)
            Array.Resize(ref _early, Math.Max(_early.Length * 2, _earlyLen + payload.Length + 1024));
        payload.CopyTo(_early.AsSpan(_earlyLen));
        _earlyMsgs.Add((ch, _earlyLen, payload.Length));
        _earlyLen += payload.Length;
    }

    private void DrainEarly(NetConnection c)
    {
        if (_earlyMsgs.Count == 0)
            return;
        foreach (var (ch, off, len) in _earlyMsgs)
        {
            if (c.State != NetConnectionState.Connected)
                break;
            OnMessage(c, ch, _early.AsSpan(off, len));
        }
        _earlyMsgs.Clear();
        _earlyLen = 0;
        _early = Array.Empty<byte>();
    }

    private void OnSystem(NetConnection c, int id, int ch, ref NetReader r)
    {
        switch (id)
        {
            case SysHello:
                if (IsHost && ch == (int)NetChannel.ReliableOrdered)
                    OnHello(c, ref r);
                break;
            case SysWelcome:
                if (IsClient && c == HostConnection)
                    OnWelcome(c, ref r);
                break;
            case SysJoined:
                if (IsClient && c.State == NetConnectionState.Connected)
                    OnRemoteJoined(c, ref r);
                break;
            case SysLeft:
                if (IsClient && c.State == NetConnectionState.Connected)
                    OnRemoteLeft(c, ref r);
                break;
            case SysPing:
                OnPing(c, ref r);
                break;
            case SysPong:
                OnPong(c, ref r);
                break;
            case SysReject:
            case SysDisconnect:
                {
                    var reason = (NetDisconnectReason)r.ReadByte();
                    var text = r.ReadString(1024);
                    if (r.Failed)
                    {
                        c._stats.Malformed++;
                        break;
                    }
                    OnRemoteClose(c, id == SysReject, reason, text);
                    break;
                }
            default:
                c._stats.Malformed++;
                MalformedMessages++;
                break;
        }
    }

    private void OnHello(NetConnection c, ref NetReader r)
    {
        if (c.State != NetConnectionState.Connecting)
            return;
        uint magic = r.ReadUInt32();
        byte ver = r.ReadByte();
        ulong hash = r.ReadUInt64();
        string? game = r.ReadString(256), version = r.ReadString(256), name = r.ReadString(256);
        bool hasPw = r.ReadBool();
        var pw = hasPw ? r.ReadRaw(32) : default;
        var why = NetDisconnectReason.None;
        string? text = null;
        if (r.Failed || magic != HelloMagic || ver != EngineNetVersion)
            why = NetDisconnectReason.WrongProtocol;
        else if (game != Config.GameId)
        {
            why = NetDisconnectReason.WrongGame;
            text = Config.GameId;
        }
        else if (hash != _protocolHash)
            why = NetDisconnectReason.WrongProtocol;
        else if (version != Config.GameVersion)
        {
            why = NetDisconnectReason.WrongVersion;
            text = Config.GameVersion;
        }
        else if (_passwordHash != null && (!hasPw || !pw.SequenceEqual(_passwordHash)))
            why = NetDisconnectReason.WrongPassword;
        else if (PeopleCount >= Config.MaxPlayers)
            why = NetDisconnectReason.ServerFull;
        else if (ApproveJoin != null)
        {
            string? refusal = null;
            try
            {
                refusal = ApproveJoin(new NetJoinRequest(name ?? "", c.Address));
            }
            catch (Exception e) { ReportHandlerError(-1, e); refusal = "refused"; }
            if (refusal != null)
            {
                why = NetDisconnectReason.Refused;
                text = refusal;
            }
        }
        if (why != NetDisconnectReason.None)
        {
            JoinsRejected++;
            c.Link.SendClose(true, why, text);
            Discard(c);
            RaiseRejected(c.Address, why);
            return;
        }
        int id = _nextPlayerId++;
        var p = new NetPlayer(id, CleanName(name, id), isHost: false, isLocal: false) { Connection = c };
        c.Player = p;
        c.State = NetConnectionState.Connected;
        c.ConnectedTime = _now;
        _players.Add(p);
        var w = NetWriter.Rent(256 + 64 * _players.Count);
        try
        {
            w.WriteVarUInt(SysWelcome);
            w.WriteVarUInt((ulong)id);
            w.WriteVarUInt((ulong)Config.MaxPlayers);
            w.WriteString(Config.SessionName);
            w.WriteVarUInt((ulong)Config.TickRate);
            w.WriteDouble(HostTime);
            w.WriteVarUInt((ulong)_players.Count);
            foreach (var q in _players)
            {
                w.WriteVarUInt((ulong)q.Id);
                w.WriteString(q.Name);
            }
            w.WriteBool(Dedicated);
            c.Link.Enqueue((int)NetChannel.ReliableOrdered, w.WrittenSpan);
            w.Reset();
            w.WriteVarUInt(SysJoined);
            w.WriteVarUInt((ulong)id);
            w.WriteString(p.Name);
            var joined = w.WrittenSpan;
            for (int i = 0; i < _conns.Count; i++)
            {
                var o = _conns[i];
                if (o != c && o.State == NetConnectionState.Connected)
                    o.Link.Enqueue((int)NetChannel.ReliableOrdered, joined);
            }
        }
        finally { w.Dispose(); }
        RaiseJoined(p);
    }

    private void OnWelcome(NetConnection c, ref NetReader r)
    {
        if (c.State != NetConnectionState.Connecting)
            return;
        int myId = r.ReadVarCount(int.MaxValue);
        int max = r.ReadVarCount(255);
        string? sname = r.ReadString(256);
        int tickRate = r.ReadVarCount(100_000);
        double hostTime = r.ReadDouble();
        int n = r.ReadVarCount(255);
        var list = new List<(int Id, string Name)>(n);
        for (int i = 0; i < n && !r.Failed; i++)
            list.Add((r.ReadVarCount(int.MaxValue), r.ReadString(256) ?? ""));
        bool dedicated = r.ReadBool();
        if (r.Failed || !list.Exists(x => x.Id == myId))
        {
            c.Fault();
            return;
        }
        Dedicated = dedicated;
        c.State = NetConnectionState.Connected;
        c.ConnectedTime = _now;
        State = NetSessionState.Connected;
        SessionName = sname ?? "";
        _hostTickRate = tickRate;
        _clockOffset = hostTime + c.Link.RttSeconds * 0.5 - _now;
        _players.Clear();
        foreach (var (id, name) in list)
        {
            var p = new NetPlayer(id, name, isHost: id == 0, isLocal: id == myId) { IsServer = dedicated && id == 0 };
            if (p.IsHost)
            {
                p.Connection = c;
                HostPlayer = p;
                c.Player = p;
            }
            if (p.IsLocal)
                LocalPlayer = p;
            _players.Add(p);
        }
        RaiseConnected();
        // the others first (host first), the local player last
        foreach (var p in _players.ToArray())
            if (!p.IsLocal && !p.IsServer)
                RaiseJoined(p);
        if (LocalPlayer != null)
            RaiseJoined(LocalPlayer);
        DrainEarly(c);
        SendPing(c, _now);
    }

    private void OnRemoteJoined(NetConnection c, ref NetReader r)
    {
        int id = r.ReadVarCount(int.MaxValue);
        string? name = r.ReadString(256);
        if (r.Failed)
        {
            c._stats.Malformed++;
            return;
        }
        foreach (var q in _players)
            if (q.Id == id)
                return;
        var p = new NetPlayer(id, name ?? "", isHost: false, isLocal: false);
        _players.Add(p);
        RaiseJoined(p);
    }

    private void OnRemoteLeft(NetConnection c, ref NetReader r)
    {
        int id = r.ReadVarCount(int.MaxValue);
        var reason = (NetDisconnectReason)r.ReadByte();
        if (r.Failed)
        {
            c._stats.Malformed++;
            return;
        }
        for (int i = 0; i < _players.Count; i++)
        {
            var p = _players[i];
            if (p.Id != id || p.IsLocal || p.IsHost)
                continue;
            _players.RemoveAt(i);
            p.IsConnected = false;
            RaiseLeft(p, reason);
            return;
        }
    }

    // ── ping / pong / clock ──

    private void SendPing(NetConnection c, double now)
    {
        Span<byte> b = stackalloc byte[16];
        var w = new NetWriter(b);
        w.WriteVarUInt(SysPing);
        w.WriteDouble(now);
        c.Link.Enqueue((int)NetChannel.Unreliable, w.WrittenSpan);
        c.LastPingSent = now;
    }

    private void OnPing(NetConnection c, ref NetReader r)
    {
        double t = r.ReadDouble();
        if (r.Failed || c.State != NetConnectionState.Connected)
            return;
        Span<byte> b = stackalloc byte[24];
        var w = new NetWriter(b);
        w.WriteVarUInt(SysPong);
        w.WriteDouble(t);
        w.WriteDouble(HostTime);
        c.Link.Enqueue((int)NetChannel.Unreliable, w.WrittenSpan);
    }

    private void OnPong(NetConnection c, ref NetReader r)
    {
        double t0 = r.ReadDouble(), remote = r.ReadDouble();
        if (r.Failed)
            return;
        double rtt = _now - t0;
        if (rtt < 0 || rtt > 30)
            return;
        c.PingRtt = rtt;
        if (!IsClient || c != HostConnection)
            return;
        _clockSamples[_clockNext] = (remote + rtt * 0.5 - _now, rtt);
        _clockNext = (_clockNext + 1) % _clockSamples.Length;
        if (_clockCount < _clockSamples.Length)
            _clockCount++;
        int best = 0;
        for (int i = 1; i < _clockCount; i++)
            if (_clockSamples[i].Rtt < _clockSamples[best].Rtt)
                best = i;
        double target = _clockSamples[best].Offset;
        if (!_clockSynced || Math.Abs(target - _clockOffset) > 0.25)
        {
            _clockOffset = target;
            _clockSynced = true;
        }
        else
            _clockOffset += (target - _clockOffset) * 0.2;
    }

    // ── sending ──

    private int ChannelOf(NetChannel? channel, NetChannel fallback)
    {
        int ch = (int)(channel ?? fallback);
        if ((uint)ch >= (uint)Config.ChannelCount)
            throw new ArgumentOutOfRangeException(nameof(channel), $"net: channel {ch} is not configured");
        return ch;
    }

    private static void Serialize<T>(ref NetWriter w, int id, in T message) where T : INetMessage
    {
        w.WriteVarUInt((ulong)(id + SystemIdCount));
        T copy = message;
        copy.Write(ref w);
    }

    /// <summary>To one player: host → a client; anyone → the host player; to the local player it runs the local handler now.
    /// False when the player is not reachable (left, or another client) or the message is too large for the channel.</summary>
    public bool Send<T>(NetPlayer to, in T message, NetChannel? channel = null) where T : INetMessage
    {
        var e = Messages.Require<T>();
        int ch = ChannelOf(channel, e.Channel);
        var w = NetWriter.Rent(256);
        try
        {
            Serialize(ref w, e.Id, in message);
            return SendWire(to, ch, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    /// <summary>Host → every connected client (serialized once), and the host's own handler with
    /// <paramref name="includeLocal"/>. Returns the number of recipients.</summary>
    public int SendToAll<T>(in T message, NetChannel? channel = null, NetPlayer? except = null, bool includeLocal = false) where T : INetMessage
    {
        if (!IsHost)
            throw new InvalidOperationException("net: SendToAll is host → clients (a client sends to the host)");
        var e = Messages.Require<T>();
        int ch = ChannelOf(channel, e.Channel);
        var w = NetWriter.Rent(256);
        try
        {
            Serialize(ref w, e.Id, in message);
            return BroadcastWire(ch, w.WrittenSpan, except, includeLocal);
        }
        finally { w.Dispose(); }
    }

    /// <summary>Client → host. On the host it runs the host's own handler (sender: the host player).</summary>
    public bool SendToHost<T>(in T message, NetChannel? channel = null) where T : INetMessage
    {
        var to = HostPlayer;
        if (to == null)
            return false;
        return Send(to, in message, channel);
    }

    /// <summary>A raw message (<see cref="NetMessageRegistry.RegisterRaw"/>): <paramref name="body"/> is written by the caller.</summary>
    public bool SendRaw(NetPlayer to, ushort id, ReadOnlySpan<byte> body, NetChannel? channel = null)
    {
        var e = Messages.Find(id) ?? throw new InvalidOperationException($"net: raw id {id} is not registered");
        int ch = ChannelOf(channel, e.Channel);
        var w = NetWriter.Rent(body.Length + 8);
        try
        {
            w.WriteVarUInt((ulong)(id + SystemIdCount));
            w.WriteRaw(body);
            return SendWire(to, ch, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    public int SendRawToAll(ushort id, ReadOnlySpan<byte> body, NetChannel? channel = null, NetPlayer? except = null, bool includeLocal = false)
    {
        if (!IsHost)
            throw new InvalidOperationException("net: SendRawToAll is host → clients");
        var e = Messages.Find(id) ?? throw new InvalidOperationException($"net: raw id {id} is not registered");
        int ch = ChannelOf(channel, e.Channel);
        var w = NetWriter.Rent(body.Length + 8);
        try
        {
            w.WriteVarUInt((ulong)(id + SystemIdCount));
            w.WriteRaw(body);
            return BroadcastWire(ch, w.WrittenSpan, except, includeLocal);
        }
        finally { w.Dispose(); }
    }

    public bool SendRawToHost(ushort id, ReadOnlySpan<byte> body, NetChannel? channel = null)
        => HostPlayer != null && SendRaw(HostPlayer, id, body, channel);

    /// <summary>A raw message on an unreliable channel whose delivery is reported to <see cref="DeliveryListener"/> with
    /// <paramref name="token"/> (non-zero). On a link that cannot track (<see cref="NetConnection.TracksDelivery"/> false) it is
    /// sent untracked.</summary>
    public bool SendRawTracked(NetPlayer to, ushort id, ReadOnlySpan<byte> body, uint token, NetChannel? channel = null)
    {
        if (token == 0)
            throw new ArgumentOutOfRangeException(nameof(token), "net: delivery tokens are non-zero");
        var e = Messages.Find(id) ?? throw new InvalidOperationException($"net: raw id {id} is not registered");
        int ch = ChannelOf(channel, e.Channel);
        if (State != NetSessionState.Connected || to.IsLocal)
            return false;
        var c = IsHost ? to.Connection : (to.IsHost ? HostConnection : null);
        if (c == null || c.State != NetConnectionState.Connected)
            return false;
        var w = NetWriter.Rent(body.Length + 8);
        try
        {
            w.WriteVarUInt((ulong)(id + SystemIdCount));
            w.WriteRaw(body);
            return c.Link.EnqueueTracked(ch, w.WrittenSpan, token);
        }
        finally { w.Dispose(); }
    }

    internal void OnTokenDelivered(NetConnection c, uint token) => DeliveryListener?.OnDelivered(c, token);
    internal void OnTokenLost(NetConnection c, uint token) => DeliveryListener?.OnLost(c, token);

    // ── engine wiring ──

    private Action? _engineBegin, _engineEnd;
    /// <summary>The session runs on the engine's frame (<see cref="AttachToEngine"/>) — a dedicated server's tick raises it too.</summary>
    public bool AttachedToEngine => _engineBegin != null;

    /// <summary>[net] Runs this session from the engine's frame: <see cref="Update"/> at the start of every engine frame (before
    /// the game's tick, also while the game is paused, so keepalives continue), <see cref="EndOfFrame"/> then <see cref="Flush"/>
    /// at its end. <see cref="DetachFromEngine"/> (or Dispose) stops it.</summary>
    public void AttachToEngine()
    {
        if (_engineBegin != null)
            return;
        _engineBegin = Update;
        _engineEnd = () => { try { EndOfFrame?.Invoke(); } catch (Exception e) { ReportHandlerError("event EndOfFrame", e); } Flush(); };
        EngineFrame.Begin += _engineBegin;
        EngineFrame.End += _engineEnd;
    }

    public void DetachFromEngine()
    {
        if (_engineBegin == null)
            return;
        EngineFrame.Begin -= _engineBegin;
        EngineFrame.End -= _engineEnd;
        _engineBegin = _engineEnd = null;
    }

    public bool IsAttachedToEngine => _engineBegin != null;

    private bool SendWire(NetPlayer to, int ch, ReadOnlySpan<byte> wire)
    {
        if (State != NetSessionState.Connected)
            return false;
        if (to.IsLocal)
        {
            DispatchLocal(wire);
            return true;
        }
        var c = IsHost ? to.Connection : (to.IsHost ? HostConnection : null);
        if (c == null || c.State != NetConnectionState.Connected)
            return false;
        return c.Link.Enqueue(ch, wire);
    }

    private int BroadcastWire(int ch, ReadOnlySpan<byte> wire, NetPlayer? except, bool includeLocal)
    {
        if (State != NetSessionState.Connected)
            return 0;
        int n = 0;
        for (int i = 0; i < _conns.Count; i++)
        {
            var c = _conns[i];
            if (c.State != NetConnectionState.Connected || (except != null && c.Player == except))
                continue;
            if (c.Link.Enqueue(ch, wire))
                n++;
        }
        if (includeLocal && LocalPlayer != null && except != LocalPlayer)
        {
            DispatchLocal(wire);
            n++;
        }
        return n;
    }

    private void DispatchLocal(ReadOnlySpan<byte> wire)
    {
        var r = new NetReader(wire);
        int id = (int)r.ReadVarUInt() - SystemIdCount;
        Dispatch(LocalPlayer!, id, ref r, null);
    }

    // ── handlers ──

    /// <summary>Adds a handler for a registered message type (several handlers run in the order added).</summary>
    public void On<T>(NetHandler<T> handler) where T : INetMessage, new()
    {
        var e = Messages.Require<T>();
        Grow(e.Id);
        if (_handlers[e.Id] is NetDispatch<T> d)
            d.Handler += handler;
        else
            _handlers[e.Id] = new NetDispatch<T> { Handler = handler };
    }

    public void Off<T>(NetHandler<T> handler) where T : INetMessage, new()
    {
        var e = Messages.Require<T>();
        if (e.Id < _handlers.Length && _handlers[e.Id] is NetDispatch<T> d)
            d.Handler -= handler;
    }

    /// <summary>A handler for a raw id (<see cref="NetMessageRegistry.RegisterRaw"/>).</summary>
    public void OnRaw(ushort id, NetRawHandler handler)
    {
        if (Messages.Find(id) == null)
            throw new InvalidOperationException($"net: raw id {id} is not registered");
        Grow(id);
        if (_handlers[id] is NetRawDispatch d)
            d.Handler += handler;
        else
            _handlers[id] = new NetRawDispatch { Handler = handler };
    }

    private void Grow(int id)
    {
        if (id < _handlers.Length)
            return;
        int n = _handlers.Length;
        while (n <= id)
            n *= 2;
        Array.Resize(ref _handlers, n);
    }

    // ── helpers ──

    private static byte[] PasswordHash(string gameId, string password)
        => SHA256.HashData(Encoding.UTF8.GetBytes("bdvnet|" + gameId + "|" + password));

    private static string CleanName(string? name, int id)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Player " + id;
        name = name.Trim();
        var sb = new StringBuilder(name.Length);
        foreach (char ch in name)
            if (!char.IsControl(ch))
                sb.Append(ch);
        var s = sb.ToString();
        return s.Length == 0 ? "Player " + id : (s.Length > 32 ? s[..32] : s);
    }

    public override string ToString() => $"NetSession {Role} {State} ({_players.Count} players, {Transport.Name} {Transport.LocalAddress})";
}
