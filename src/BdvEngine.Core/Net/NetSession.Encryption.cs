namespace BdvEngine.Net;

// Encryption of a session that crosses a network: the game hands over a UdpTransport, the session seals it.
public sealed partial class NetSession
{
    /// <summary>Set to 1 on the host and every client to send plain datagrams (to read them with a packet
    /// sniffer).</summary>
    private const string PlainVariable = "BDV_NET_PLAIN";

    private SecureTransport? _sealed;

    /// <summary>Whether this session's datagrams are encrypted (<see cref="NetConfig.Encrypt"/>). False too when the
    /// game brought its own <see cref="SecureTransport"/>, or a transport that never leaves the machine or encrypts by
    /// itself (loopback, Steam).</summary>
    public bool Encrypted => _sealed != null;

    /// <summary>The encryption around the game's transport (its counters, the host's fingerprint), or null.</summary>
    public SecureTransport? Sealed => _sealed;

    /// <summary>Puts a <see cref="SecureTransport"/> around UDP. It hides the messages and the password, and a host
    /// answers only addresses that proved they are theirs: a forged join cannot make it send its world to a
    /// stranger.</summary>
    private void SealTransport(NetRole role)
    {
        if (_dgram == null || !Config.Encrypt || !LeavesTheMachine(_dgram))
            return;
        if (Environment.GetEnvironmentVariable(PlainVariable) == "1")
            return;
        var security = Config.Security ?? new NetSecurity
        {
            HandshakeTimeout = Config.HandshakeTimeoutSeconds + 2,
            IdleTimeout = Math.Max(30, Config.TimeoutSeconds * 2),
        };
        _sealed = new SecureTransport(_dgram, security, isServer: role == NetRole.Host) { Clock = () => Clock() };
        _dgram = _sealed;
    }

    private static bool LeavesTheMachine(ITransport transport) => transport switch
    {
        UdpTransport => true,
        NetSim bad => LeavesTheMachine(bad.Inner),
        _ => false,
    };
}
