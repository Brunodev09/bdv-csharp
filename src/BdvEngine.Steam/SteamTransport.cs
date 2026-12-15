using System.Runtime.InteropServices;
using BdvEngine.Net;
using Steamworks;

namespace BdvEngine.Steam;

/// <summary>
/// The engine's Net session over Steam (docs/native/net.md): an <see cref="IMessageTransport"/> on Steam Networking Sockets —
/// P2P connections to a Steam id through Valve's relay (no port forwarding, NAT traversal, encryption and its own
/// reliability, fragmentation up to 512 KB), so the session skips its channel layer. A peer's address is its Steam id
/// (<c>NetAddress.FromId(steamId)</c>).
/// <list type="bullet">
/// <item>Host: <c>new SteamTransport(host: true)</c> opens a P2P listen socket on virtual port <see cref="VirtualPort"/> and
/// accepts every connection (the session's handshake then decides: game id, protocol, password, room).</item>
/// <item>Client: <c>Connect(NetAddress.FromId(hostSteamId))</c> — usually the lobby's owner (<see cref="SteamLobby.Owner"/>).</item>
/// <item>Channels: Steam's connection-oriented sockets have no per-message channel, so the channel goes as the message's
/// first byte; reliable deliveries use Steam's reliable (ordered) sends, unreliable ones its unreliable no-delay sends.</item>
/// <item>Main thread only. Steam's connection-status callbacks fire from <see cref="SteamHost.Pump"/> (or this transport's
/// own <see cref="TryPollEvent"/>, which runs <c>SteamNetworkingSockets.RunCallbacks</c> once a frame).</item>
/// </list>
/// No allocation per message: sends copy into one pinned buffer; receives copy into one reused buffer and release Steam's
/// message at once.
/// </summary>
public sealed unsafe class SteamTransport : IMessageTransport
{
    /// <summary>The P2P virtual port the game listens / connects on.</summary>
    public const int VirtualPort = 7;
    public string Name => "steam";
    public NetAddress LocalAddress { get; }
    /// <summary>Steam's limit is 512 KB a message; the session splits larger reliable ones (one byte goes to the channel).</summary>
    public int MaxMessageSize => 256 * 1024;
    public readonly bool IsHost;

    private readonly HSteamListenSocket _listen = HSteamListenSocket.Invalid;
    private readonly HSteamNetPollGroup _poll = HSteamNetPollGroup.Invalid;
    private readonly Dictionary<ulong, HSteamNetConnection> _byPeer = new();
    private readonly Dictionary<uint, ulong> _peerOf = new();
    private readonly Queue<(NetAddress Peer, NetTransportEvent Ev)> _events = new();
    private readonly Callback<SteamNetConnectionStatusChangedCallback_t> _status;
    private readonly IntPtr[] _msgs = new IntPtr[64];
    private int _msgN, _msgI;
    private byte[] _recv = new byte[64 * 1024];
    private readonly byte[] _send = new byte[256 * 1024 + 1];
    private GCHandle _sendPin;
    private bool _pumped, _closed;
    private HSteamNetConnection _client = HSteamNetConnection.Invalid;   // (client mode: its one connection, polled directly)

    public SteamTransport(bool host)
    {
        if (!SteamHost.Ready) throw new InvalidOperationException("SteamTransport: Steam is not ready (" + (SteamHost.Error ?? "SteamHost.Init not called") + ")");
        IsHost = host; LocalAddress = NetAddress.FromId(SteamHost.Me);
        _sendPin = GCHandle.Alloc(_send, GCHandleType.Pinned);
        _status = Callback<SteamNetConnectionStatusChangedCallback_t>.Create(OnStatus);
        _poll = SteamNetworkingSockets.CreatePollGroup();
        if (host) _listen = SteamNetworkingSockets.CreateListenSocketP2P(VirtualPort, 0, null);
    }

    public void Connect(in NetAddress host)
    {
        if (_closed || host.Kind != NetAddressKind.Id) return;
        var id = new SteamNetworkingIdentity(); id.SetSteamID64(host.Lo);
        var c = SteamNetworkingSockets.ConnectP2P(ref id, VirtualPort, 0, null);
        if (c == HSteamNetConnection.Invalid) { _events.Enqueue((host, NetTransportEvent.Disconnected)); return; }
        Track(c, host.Lo); _client = c;
    }

    private void Track(HSteamNetConnection c, ulong peer)
    {
        _byPeer[peer] = c; _peerOf[c.m_HSteamNetConnection] = peer;
        SteamNetworkingSockets.SetConnectionPollGroup(c, _poll);
    }
    private void Drop(HSteamNetConnection c, bool linger)
    {
        if (_peerOf.Remove(c.m_HSteamNetConnection, out var peer)) { _byPeer.Remove(peer); _events.Enqueue((NetAddress.FromId(peer), NetTransportEvent.Disconnected)); }
        SteamNetworkingSockets.CloseConnection(c, 0, null, linger);
        if (c == _client) _client = HSteamNetConnection.Invalid;
    }

    private void OnStatus(SteamNetConnectionStatusChangedCallback_t s)
    {
        if (_closed) return;
        var c = s.m_hConn; var state = s.m_info.m_eState; ulong peer = s.m_info.m_identityRemote.GetSteamID64();
        switch (state)
        {
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connecting:
                // a peer knocks on our listen socket: take it in (the session's handshake decides whether it stays)
                if (IsHost && s.m_info.m_hListenSocket == _listen && SteamNetworkingSockets.AcceptConnection(c) == EResult.k_EResultOK) Track(c, peer);
                break;
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_Connected:
                if (!_peerOf.ContainsKey(c.m_HSteamNetConnection)) Track(c, peer);
                _events.Enqueue((NetAddress.FromId(peer), NetTransportEvent.Connected));
                break;
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ClosedByPeer:
            case ESteamNetworkingConnectionState.k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                Drop(c, false);
                break;
        }
    }

    public void Send(in NetAddress to, NetDelivery delivery, int channel, ReadOnlySpan<byte> message)
    {
        if (_closed || to.Kind != NetAddressKind.Id || !_byPeer.TryGetValue(to.Lo, out var c)) return;
        if (message.Length > MaxMessageSize) throw new ArgumentException($"steam: message of {message.Length} B > {MaxMessageSize} B");
        _send[0] = (byte)channel; message.CopyTo(_send.AsSpan(1));
        int flags = delivery is NetDelivery.ReliableOrdered or NetDelivery.ReliableUnordered ? Constants.k_nSteamNetworkingSend_Reliable : Constants.k_nSteamNetworkingSend_UnreliableNoDelay;
        SteamNetworkingSockets.SendMessageToConnection(c, _sendPin.AddrOfPinnedObject(), (uint)(message.Length + 1), flags, out _);
    }

    public bool TryReceive(out NetAddress from, out int channel, out ReadOnlySpan<byte> message)
    {
        from = default; channel = 0; message = default;
        if (_closed) return false;
        while (true)
        {
            if (_msgI >= _msgN)
            {
                _msgI = 0; _msgN = SteamNetworkingSockets.ReceiveMessagesOnPollGroup(_poll, _msgs, _msgs.Length);
                if (_msgN <= 0) { _msgN = 0; return false; }
            }
            var p = _msgs[_msgI++];
            // (SteamNetworkingMessage_t's head, read in place — no marshalling, no allocation: void* m_pData; int m_cbSize;
            // HSteamNetConnection m_conn)
            byte* bp = (byte*)p; IntPtr data = *(IntPtr*)bp; int n = *(int*)(bp + IntPtr.Size); uint conn = *(uint*)(bp + IntPtr.Size + 4);
            ulong peer = 0; bool ok = n >= 1 && _peerOf.TryGetValue(conn, out peer);
            if (ok)
            {
                if (_recv.Length < n) _recv = new byte[Math.Max(n, _recv.Length * 2)];
                new ReadOnlySpan<byte>((void*)data, n).CopyTo(_recv);
                SteamNetworkingMessage_t.Release(p);
                from = NetAddress.FromId(peer); channel = _recv[0]; message = new ReadOnlySpan<byte>(_recv, 1, n - 1);
                return true;
            }
            SteamNetworkingMessage_t.Release(p);
        }
    }

    public bool TryPollEvent(out NetAddress peer, out NetTransportEvent ev)
    {
        if (!_pumped && !_closed) { _pumped = true; SteamNetworkingSockets.RunCallbacks(); }
        if (_events.TryDequeue(out var e)) { peer = e.Peer; ev = e.Ev; return true; }
        peer = default; ev = default; return false;
    }

    public void Disconnect(in NetAddress peer)
    {
        if (peer.Kind == NetAddressKind.Id && _byPeer.TryGetValue(peer.Lo, out var c)) Drop(c, linger: true);
    }

    public void Flush()
    {
        _pumped = false;
        foreach (var c in _byPeer.Values) SteamNetworkingSockets.FlushMessagesOnConnection(c);
    }

    public bool TryGetStats(in NetAddress peer, ref NetStats stats)
    {
        if (peer.Kind != NetAddressKind.Id || !_byPeer.TryGetValue(peer.Lo, out var c)) return false;
        var st = new SteamNetConnectionRealTimeStatus_t(); var lanes = new SteamNetConnectionRealTimeLaneStatus_t();
        if (SteamNetworkingSockets.GetConnectionRealTimeStatus(c, ref st, 0, ref lanes) != EResult.k_EResultOK) return false;
        stats.RttMs = st.m_nPing; stats.Loss = Math.Clamp(1 - st.m_flConnectionQualityLocal, 0, 1);
        stats.BytesInPerSec = st.m_flInBytesPerSec; stats.BytesOutPerSec = st.m_flOutBytesPerSec;
        stats.PacketsInPerSec = st.m_flInPacketsPerSec; stats.PacketsOutPerSec = st.m_flOutPacketsPerSec;
        return true;
    }

    public void Dispose()
    {
        if (_closed) return;
        foreach (var c in _byPeer.Values.ToArray()) SteamNetworkingSockets.CloseConnection(c, 0, "closing", true);
        _byPeer.Clear(); _peerOf.Clear(); _closed = true;
        if (_listen != HSteamListenSocket.Invalid) SteamNetworkingSockets.CloseListenSocket(_listen);
        if (_poll != HSteamNetPollGroup.Invalid) SteamNetworkingSockets.DestroyPollGroup(_poll);
        _status.Dispose();
        if (_sendPin.IsAllocated) _sendPin.Free();
    }
}
