// [net] BdvEngine.Net: shared types — channels, delivery kinds, roles, states, disconnect reasons, per-connection stats, config.
// Plan and API: docs/native/net.md. Gate: tools/check_net.cs.
namespace BdvEngine.Net;

/// <summary>How a channel delivers its messages.</summary>
public enum NetDelivery : byte
{
    /// <summary>At most once, any order. Must fit in one packet (<see cref="NetConfig.MaxUnreliableSize"/>).</summary>
    Unreliable,
    /// <summary>At most once; a message older than one already delivered on the channel is dropped. One packet at most.</summary>
    UnreliableSequenced,
    /// <summary>Exactly once, in send order. Any size up to <see cref="NetConfig.MaxMessageSize"/> (fragmented).</summary>
    ReliableOrdered,
    /// <summary>Exactly once, in arrival order. Any size up to <see cref="NetConfig.MaxMessageSize"/> (fragmented).</summary>
    ReliableUnordered,
}

/// <summary>A channel id. The four built-in channels have the four delivery kinds; <see cref="NetConfig.ExtraChannels"/> adds
/// more from id 4 on (cast an int: <c>(NetChannel)4</c>), e.g. a second reliable-ordered stream so a big world blob doesn't hold
/// up gameplay messages.</summary>
public enum NetChannel : byte
{
    Unreliable = 0,
    UnreliableSequenced = 1,
    ReliableOrdered = 2,
    ReliableUnordered = 3,
}

public static class NetDeliveryExtensions
{
    public static bool IsReliable(this NetDelivery d) => d >= NetDelivery.ReliableOrdered;
}

public enum NetRole : byte
{
    None, Host, Client
}

/// <summary>A session's state. A host is <see cref="Connected"/> from <c>StartHost</c> until it closes.</summary>
public enum NetSessionState : byte
{
    Idle, Connecting, Connected, Disconnected
}

public enum NetConnectionState : byte
{
    Connecting, Connected, Disconnected
}

/// <summary>Why a connection or a session ended (or a join was refused).</summary>
public enum NetDisconnectReason : byte
{
    None = 0,
    /// <summary>This side called <c>Disconnect()</c>.</summary>
    Requested,
    /// <summary>The remote player left (a client's graceful disconnect, as the host sees it).</summary>
    Left,
    /// <summary>Nothing was received for <see cref="NetConfig.TimeoutSeconds"/>.</summary>
    Timeout,
    /// <summary>The host did not answer the join within <see cref="NetConfig.HandshakeTimeoutSeconds"/>.</summary>
    HandshakeTimeout,
    /// <summary>The host removed this player.</summary>
    Kicked,
    /// <summary>The host shut the session down.</summary>
    HostClosed,
    /// <summary>Different engine net version or message protocol (registry / channels / MTU differ: another build).</summary>
    WrongProtocol,
    /// <summary>Another game (<see cref="NetConfig.GameId"/>).</summary>
    WrongGame,
    /// <summary>Another game version (<see cref="NetConfig.GameVersion"/>).</summary>
    WrongVersion,
    WrongPassword,
    ServerFull,
    /// <summary>The peer sent data that broke a reliable stream (corrupt or hostile).</summary>
    Malformed,
    /// <summary>The transport closed the connection (message transports).</summary>
    TransportClosed,
    /// <summary>The host refused the join for a game-defined reason (<c>NetSession.ApproveJoin</c>).</summary>
    Refused,
    /// <summary>The same peer connected again (a restarted client on the same address).</summary>
    Replaced,
}

/// <summary>Per-connection statistics, updated by the session on the main thread (rates over the last full second).</summary>
public struct NetStats
{
    /// <summary>Smoothed round-trip time (RFC 6298), ms; includes up to one frame of ack delay on each side.</summary>
    public double RttMs;
    /// <summary>Round-trip variation (RTTVAR), ms: the jitter estimate.</summary>
    public double JitterMs;
    /// <summary>Lowest round-trip time seen, ms.</summary>
    public double MinRttMs;
    /// <summary>Current retransmission timeout, ms.</summary>
    public double RtoMs;
    /// <summary>Packet loss over the last second, 0..1 (data packets sent and not acknowledged).</summary>
    public double Loss;
    public double BytesInPerSec, BytesOutPerSec, PacketsInPerSec, PacketsOutPerSec, ResendsPerSec;

    public long BytesIn, BytesOut, PacketsIn, PacketsOut;
    public long MessagesIn, MessagesOut;
    /// <summary>Reliable fragments sent again (RTO expired before their packet was acknowledged).</summary>
    public long Resends;
    public long PacketsAcked, PacketsLost;
    /// <summary>Packets received twice (dropped).</summary>
    public long DuplicatePackets;
    /// <summary>Packets too old for the receive history (dropped).</summary>
    public long StalePackets;
    /// <summary>Packets or messages that failed to parse (dropped and counted, never thrown).</summary>
    public long Malformed;
    /// <summary>Sequenced messages dropped because a newer one was already delivered.</summary>
    public long SequencedDropped;
    /// <summary>Unreliable messages dropped because the bandwidth cap ran out this frame.</summary>
    public long UnreliableDropped;
    /// <summary>Messages refused at send time (too large for the channel).</summary>
    public long Oversize;
    /// <summary>Reliable bytes queued and not yet acknowledged (all channels).</summary>
    public long ReliablePendingBytes;
    /// <summary>Messages with no handler registered.</summary>
    public long Unhandled;

    public readonly override string ToString() =>
        $"rtt {RttMs:F1} ms ±{JitterMs:F1}, loss {Loss * 100:F1} %, in {BytesInPerSec / 1024:F1} KB/s, out {BytesOutPerSec / 1024:F1} KB/s, resends {Resends}";
}

/// <summary>
/// Session settings. Host and client must agree on everything that enters the protocol hash (<see cref="ProtocolVersion"/>,
/// <see cref="Mtu"/>, <see cref="ReliableWindow"/>, <see cref="MaxMessageSize"/>, <see cref="ExtraChannels"/> and the message
/// registry); <see cref="GameId"/> and <see cref="GameVersion"/> are checked by name so a refused join says why.
/// </summary>
public sealed class NetConfig
{
    /// <summary>The game's identity; a join from another game is refused (<see cref="NetDisconnectReason.WrongGame"/>).</summary>
    public string GameId { get; set; } = "bdv-game";
    /// <summary>The game's version; must match exactly (<see cref="NetDisconnectReason.WrongVersion"/>).</summary>
    public string GameVersion { get; set; } = "1";
    /// <summary>Bump when the wire format of the game's messages changes without a registry change.</summary>
    public uint ProtocolVersion { get; set; } = 1;
    /// <summary>Players including the host.</summary>
    public int MaxPlayers { get; set; } = 4;
    /// <summary>Host: required password (null = open). The client sends a SHA-256 of it, never the text. Over UDP
    /// <see cref="Encrypt"/> hides that too: without it, whoever sees the join could join the same way.</summary>
    public string? Password
    {
        get; set;
    }
    /// <summary>Encrypt sessions over UDP (<see cref="SecureTransport"/>). The host and its clients must agree: one
    /// plain side never gets past the handshake. Loopback and Steam are left alone (Steam encrypts by
    /// itself).</summary>
    public bool Encrypt { get; set; } = true;
    /// <summary>The keys of an encrypted session: a host's lasting identity, the fingerprint a client expects. Null:
    /// a fresh identity per run, and clients accept any (safe from listeners, not from someone who can alter the
    /// traffic).</summary>
    public NetSecurity? Security
    {
        get; set;
    }
    /// <summary>The name LAN discovery shows.</summary>
    public string SessionName { get; set; } = "BdvEngine session";

    /// <summary>Largest datagram (raw-datagram transports). 1200 fits every real path (IPv6 minimum 1280 minus headers).</summary>
    public int Mtu { get; set; } = 1200;
    /// <summary>Largest reliable message (fragmented). The world state a joining player receives must fit.</summary>
    public int MaxMessageSize { get; set; } = 8 << 20;
    /// <summary>Reliable fragments in flight per channel (power of two, 64..16384).</summary>
    public int ReliableWindow { get; set; } = 1024;
    /// <summary>Per-connection send cap in bytes per second (token bucket, 50 ms burst); 0 = none.</summary>
    public int BandwidthLimit { get; set; } = 4 << 20;

    public double TimeoutSeconds { get; set; } = 10;
    public double HandshakeTimeoutSeconds { get; set; } = 8;
    /// <summary>Keepalive and clock-sync ping period, both directions.</summary>
    public double PingInterval { get; set; } = 0.5;
    /// <summary>The host's tick rate: <c>NetSession.HostTick = floor(HostTime × TickRate)</c>.</summary>
    public int TickRate { get; set; } = 30;
    /// <summary>[wyrdmark-netzones] Raw-datagram links: an acknowledgement waits up to this long (s) for a data packet to carry it
    /// before it goes in a packet of its own (0 = an ack-only packet at every flush that has something to acknowledge, the
    /// original behaviour). 0.05 halves the datagrams of a 30–60 fps game (each one costs ~70 B with UDP/IP and encryption
    /// headers); the measured RTT includes the delay, so resend timers adapt. Bursts still ack every 8 packets at once.</summary>
    public double AckDelay
    {
        get; set;
    }

    /// <summary>Channels after the four built-ins (ids 4, 5, …).</summary>
    public NetDelivery[] ExtraChannels { get; set; } = Array.Empty<NetDelivery>();

    public int ChannelCount => 4 + ExtraChannels.Length;

    public NetDelivery DeliveryOf(int channel) => channel switch
    {
        0 => NetDelivery.Unreliable,
        1 => NetDelivery.UnreliableSequenced,
        2 => NetDelivery.ReliableOrdered,
        3 => NetDelivery.ReliableUnordered,
        _ => ExtraChannels[channel - 4],
    };

    /// <summary>Payload bytes per fragment (and the largest unreliable message): <see cref="Mtu"/> − 32.</summary>
    public int FragmentSize => Mtu - 32;
    /// <summary>Largest message on an unreliable channel (one packet).</summary>
    public int MaxUnreliableSize => FragmentSize;

    internal void Validate()
    {
        if (Mtu < 256 || Mtu > 16000)
            throw new ArgumentOutOfRangeException(nameof(Mtu), "256..16000");
        if (ReliableWindow < 64 || ReliableWindow > 16384 || (ReliableWindow & (ReliableWindow - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(ReliableWindow), "a power of two in 64..16384");
        if (ChannelCount > 32)
            throw new ArgumentOutOfRangeException(nameof(ExtraChannels), "32 channels at most");
        if (MaxPlayers < 1 || MaxPlayers > 255)
            throw new ArgumentOutOfRangeException(nameof(MaxPlayers));
        if (MaxMessageSize < Mtu)
            throw new ArgumentOutOfRangeException(nameof(MaxMessageSize));
        if ((long)MaxMessageSize / FragmentSize > 60000)
            throw new ArgumentOutOfRangeException(nameof(MaxMessageSize), "too many fragments for the MTU");
        if (TickRate < 1)
            throw new ArgumentOutOfRangeException(nameof(TickRate));
    }
}
