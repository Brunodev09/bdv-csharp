// [net] LAN discovery: a host answers broadcast probes on a discovery port with its session name, players and game port; a
// client broadcasts probes and lists the hosts it hears. Tiny traffic, so both sides use a non-blocking socket polled on the
// main thread (no thread, never blocks).
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BdvEngine.Net;

/// <summary>A host heard on the LAN.</summary>
public sealed class LanHostInfo
{
    /// <summary>The host's game endpoint (its address as seen from here, and its game port): pass it to <c>NetSession.Connect</c>.</summary>
    public NetAddress Address
    {
        get; internal set;
    }
    public string SessionName { get; internal set; } = "";
    public string HostPlayer { get; internal set; } = "";
    public int Players
    {
        get; internal set;
    }
    public int MaxPlayers
    {
        get; internal set;
    }
    public string GameVersion { get; internal set; } = "";
    public bool HasPassword
    {
        get; internal set;
    }
    /// <summary>Random per host session: the same host heard on two interfaces is listed once.</summary>
    public ulong InstanceId
    {
        get; internal set;
    }
    /// <summary>Probe → answer time, ms.</summary>
    public double PingMs
    {
        get; internal set;
    }
    public double LastSeen
    {
        get; internal set;
    }
    public override string ToString() => $"{SessionName} ({Players}/{MaxPlayers}) at {Address}{(HasPassword ? " [password]" : "")}";
}

internal static class LanWire
{
    public const uint ProbeMagic = 0x51564442;   // "BDVQ"
    public const uint AnswerMagic = 0x41564442;  // "BDVA"
    public const byte Version = 1;
}

/// <summary>
/// [net] Client side of LAN discovery.
/// <code>
/// var lan = new LanDiscovery("malleus");          // the game id hosts must match
/// lan.Probe();                                    // broadcast (every IPv4 interface + 255.255.255.255 + 127.0.0.1)
/// // every frame:
/// lan.Update();
/// foreach (var h in lan.Hosts) ui.Row(h.SessionName, h.Players, h.MaxPlayers);
/// session.Connect(lan.Hosts[0].Address, "Konrad");
/// </code>
/// Hosts not heard for <see cref="ExpireSeconds"/> drop off the list; call <see cref="Probe"/> again every second or two while the
/// list is shown.
/// </summary>
public sealed class LanDiscovery : IDisposable
{
    public const int DefaultPort = 47_777;

    private readonly Socket _socket;
    private readonly string _gameId;
    private readonly int _port;
    private readonly List<LanHostInfo> _hosts = new();
    private readonly byte[] _buf = new byte[1500];
    private readonly SocketAddress _from = new(AddressFamily.InterNetwork);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private ulong _nonce;
    private double _probeTime;
    private List<IPAddress>? _targets;

    public IReadOnlyList<LanHostInfo> Hosts => _hosts;
    public double ExpireSeconds { get; set; } = 5;
    /// <summary>Extra addresses to probe (unicast: a host on another subnet).</summary>
    public List<IPAddress> ExtraTargets { get; } = new();
    public event Action<LanHostInfo>? HostFound;
    public long ProbesSent
    {
        get; private set;
    }
    public long AnswersReceived
    {
        get; private set;
    }

    public LanDiscovery(string gameId, int discoveryPort = DefaultPort)
    {
        _gameId = gameId;
        _port = discoveryPort;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true, Blocking = false };
        _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        _nonce = (ulong)Random.Shared.NextInt64();
    }

    /// <summary>Broadcast addresses of the up IPv4 interfaces, the limited broadcast and 127.0.0.1.</summary>
    public static List<IPAddress> BroadcastTargets()
    {
        var list = new List<IPAddress> { IPAddress.Loopback, IPAddress.Broadcast };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up)
                    continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address))
                        continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask?.GetAddressBytes();
                    if (mask == null || mask.Length != 4)
                        continue;
                    var bc = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bc[i] = (byte)(ip[i] | ~mask[i]);
                    var a = new IPAddress(bc);
                    if (!list.Contains(a))
                        list.Add(a);
                }
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    /// <summary>Sends one probe to every target.</summary>
    public void Probe()
    {
        _targets ??= BroadcastTargets();
        Span<byte> b = stackalloc byte[300];
        var w = new NetWriter(b);
        w.WriteUInt32(LanWire.ProbeMagic);
        w.WriteByte(LanWire.Version);
        w.WriteString(_gameId);
        _nonce++;
        w.WriteUInt64(_nonce);
        var data = w.WrittenSpan;
        _probeTime = _clock.Elapsed.TotalSeconds;
        foreach (var t in _targets)
            SendTo(t, data);
        foreach (var t in ExtraTargets)
            SendTo(t, data);
    }

    private void SendTo(IPAddress target, ReadOnlySpan<byte> data)
    {
        try
        {
            _socket.SendTo(data, SocketFlags.None, new IPEndPoint(target, _port));
            ProbesSent++;
        }
        catch (SocketException) { }   // an interface without broadcast, no route
    }

    /// <summary>Reads the answers that arrived (non-blocking) and expires silent hosts.</summary>
    public void Update()
    {
        double now = _clock.Elapsed.TotalSeconds;
        while (true)
        {
            int n;
            try
            {
                if (_socket.Available <= 0)
                    break;
                n = _socket.ReceiveFrom(_buf, SocketFlags.None, _from);
            }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            OnAnswer(_buf.AsSpan(0, n), NetAddress.FromSocketAddress(_from), now);
        }
        for (int i = _hosts.Count - 1; i >= 0; i--)
            if (now - _hosts[i].LastSeen > ExpireSeconds)
                _hosts.RemoveAt(i);
    }

    private void OnAnswer(ReadOnlySpan<byte> data, NetAddress from, double now)
    {
        var r = new NetReader(data);
        if (r.ReadUInt32() != LanWire.AnswerMagic || r.ReadByte() != LanWire.Version)
            return;
        string? game = r.ReadString(256);
        ulong nonce = r.ReadUInt64();
        ulong instance = r.ReadUInt64();
        string? session = r.ReadString(256);
        string? hostPlayer = r.ReadString(256);
        int players = r.ReadVarCount(255), max = r.ReadVarCount(255);
        int port = r.ReadUInt16();
        string? version = r.ReadString(256);
        bool pw = r.ReadBool();
        if (r.Failed || game != _gameId || !from.IsValid)
            return;
        AnswersReceived++;
        LanHostInfo? h = null;
        foreach (var x in _hosts)
        if (x.InstanceId == instance)
        {
            h = x;
            break;
        }
        bool isNew = h == null;
        h ??= new LanHostInfo { InstanceId = instance, Address = from.WithPort(port) };
        h.SessionName = session ?? "";
        h.HostPlayer = hostPlayer ?? "";
        h.Players = players;
        h.MaxPlayers = max;
        h.GameVersion = version ?? "";
        h.HasPassword = pw;
        h.LastSeen = now;
        if (nonce == _nonce)
            h.PingMs = (now - _probeTime) * 1000;
        if (isNew)
        {
            _hosts.Add(h);
            HostFound?.Invoke(h);
        }
    }

    public void Dispose()
    {
        try
        {
            _socket.Close();
        }
        catch { }
    }
}

/// <summary>[net] Host side of LAN discovery (<c>NetSession.AdvertiseOnLan</c> owns one and polls it in <c>Update</c>).</summary>
public sealed class LanResponder : IDisposable
{
    private readonly Socket _socket;
    private readonly byte[] _in = new byte[1500];
    private readonly byte[] _out = new byte[1500];
    private readonly SocketAddress _from = new(AddressFamily.InterNetwork);
    public int Port
    {
        get;
    }
    public ulong InstanceId { get; } = (ulong)Random.Shared.NextInt64();
    public long ProbesAnswered
    {
        get; private set;
    }

    public LanResponder(int discoveryPort = LanDiscovery.DefaultPort)
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false, EnableBroadcast = true };
        try
        {
            // several hosts on one machine share the port (SO_REUSEADDR; .NET adds SO_REUSEPORT on BSD/macOS)
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _socket.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
        }
        catch { _socket.Dispose(); throw; }
        Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
    }

    /// <summary>Answers every pending probe for <paramref name="gameId"/> (non-blocking).</summary>
    public void Poll(string gameId, string sessionName, string hostPlayer, int players, int maxPlayers, int gamePort, string gameVersion, bool hasPassword)
    {
        while (true)
        {
            int n;
            try
            {
                if (_socket.Available <= 0)
                    return;
                n = _socket.ReceiveFrom(_in, SocketFlags.None, _from);
            }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            var r = new NetReader(_in.AsSpan(0, n));
            if (r.ReadUInt32() != LanWire.ProbeMagic || r.ReadByte() != LanWire.Version)
                continue;
            var game = r.ReadString(256);
            ulong nonce = r.ReadUInt64();
            if (r.Failed || game != gameId)
                continue;
            var w = new NetWriter(_out);
            w.WriteUInt32(LanWire.AnswerMagic);
            w.WriteByte(LanWire.Version);
            w.WriteString(gameId);
            w.WriteUInt64(nonce);
            w.WriteUInt64(InstanceId);
            w.WriteString(sessionName.Length > 64 ? sessionName[..64] : sessionName);
            w.WriteString(hostPlayer.Length > 64 ? hostPlayer[..64] : hostPlayer);
            w.WriteVarUInt((ulong)players);
            w.WriteVarUInt((ulong)maxPlayers);
            w.WriteUInt16((ushort)gamePort);
            w.WriteString(gameVersion.Length > 64 ? gameVersion[..64] : gameVersion);
            w.WriteBool(hasPassword);
            if (w.Overflowed)
                continue;
            try
            {
                _socket.SendTo(w.WrittenSpan, SocketFlags.None, _from);
                ProbesAnswered++;
            }
            catch (SocketException) { }
        }
    }

    public void Dispose()
    {
        try
        {
            _socket.Close();
        }
        catch { }
    }
}
