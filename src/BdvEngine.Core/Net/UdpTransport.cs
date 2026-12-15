// [net] UdpTransport: direct IP (IPv4, or IPv6 dual-mode) over a System.Net.Sockets socket. A background thread receives into
// a lock-free ring; the main thread drains it (TryReceive) and sends. Allocation-free after the first datagram from each peer.
using System.Net;
using System.Net.Sockets;

namespace BdvEngine.Net;

/// <summary>
/// [net] A UDP datagram transport.
/// <code>
/// var udp = UdpTransport.Bind(7777);                 // host: a known port (0.0.0.0)
/// var udp = UdpTransport.Bind();                     // client: any free port
/// var udp6 = UdpTransport.Bind(7777, ipv6: true);    // IPv6 dual-mode: IPv4 peers too
/// </code>
/// <para>Threading: one receive thread per transport ("bdv-net-udp") blocks in <c>poll</c> (100 ms, so close is prompt), receives
/// with the allocation-free <c>ReceiveFrom(Span, SocketFlags, SocketAddress)</c> straight into a slot of a single-producer /
/// single-consumer ring (<see cref="QueueCapacity"/> datagrams; full → dropped and counted), and never touches session state.
/// <see cref="Send"/> and <see cref="TryReceive"/> are main-thread only. Sends never block in practice (a large socket send buffer;
/// an error is counted, not thrown). On Windows the ICMP "port unreachable" reset (SIO_UDP_CONNRESET) is turned off.</para>
/// <para>LAN discovery lives next to it: <see cref="LanDiscovery"/> (client) and <c>NetSession.AdvertiseOnLan</c> (host).</para>
/// </summary>
public sealed class UdpTransport : ITransport
{
    public const int DefaultQueueCapacity = 4096;
    public const int DefaultMaxDatagram = 1500;

    private readonly Socket _socket;
    private readonly DatagramQueue _queue;
    private readonly Thread _thread;
    private readonly bool _v6;
    private volatile bool _running = true;
    private readonly Dictionary<NetAddress, SocketAddress> _sendAddrs = new();   // main thread

    public string Name => _v6 ? "udp6" : "udp";
    public NetAddress LocalAddress
    {
        get;
    }
    public int Port
    {
        get;
    }
    public int MaxDatagramSize
    {
        get;
    }
    public int QueueCapacity => _queue.Capacity;

    // receive-thread counters (read anywhere; 64-bit reads are atomic on the engine's platforms)
    public long DatagramsIn => Volatile.Read(ref _in);
    public long DatagramsDropped => Volatile.Read(ref _dropped);
    public long ReceiveErrors => Volatile.Read(ref _recvErrors);
    // main-thread counters
    public long DatagramsOut
    {
        get; private set;
    }
    public long SendErrors
    {
        get; private set;
    }
    public long BytesOut
    {
        get; private set;
    }
    private long _in, _dropped, _recvErrors;

    /// <summary>Binds a UDP socket. <paramref name="address"/>: null = any (0.0.0.0, or :: with <paramref name="ipv6"/>).</summary>
    public static UdpTransport Bind(int port = 0, IPAddress? address = null, bool ipv6 = false,
        int queueCapacity = DefaultQueueCapacity, int maxDatagram = DefaultMaxDatagram)
        => new(new IPEndPoint(address ?? (ipv6 ? IPAddress.IPv6Any : IPAddress.Any), port), queueCapacity, maxDatagram);

    public UdpTransport(IPEndPoint bind, int queueCapacity = DefaultQueueCapacity, int maxDatagram = DefaultMaxDatagram)
    {
        _v6 = bind.AddressFamily == AddressFamily.InterNetworkV6;
        MaxDatagramSize = maxDatagram;
        _socket = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (_v6)
                _socket.DualMode = true;
            try
            {
                _socket.ReceiveBufferSize = 4 << 20;
            }
            catch (SocketException) { }
            try
            {
                _socket.SendBufferSize = 1 << 20;
            }
            catch (SocketException) { }
            if (OperatingSystem.IsWindows())
            {
                const int SIO_UDP_CONNRESET = -1744830452;
                try
                {
                    _socket.IOControl(SIO_UDP_CONNRESET, new byte[4], null);
                }
                catch (SocketException) { }
            }
            _socket.Bind(bind);
        }
        catch { _socket.Dispose(); throw; }
        var local = (IPEndPoint)_socket.LocalEndPoint!;
        Port = local.Port;
        LocalAddress = NetAddress.FromEndPoint(local);
        _queue = new DatagramQueue(queueCapacity, maxDatagram);
        _thread = new Thread(ReceiveLoop) { IsBackground = true, Name = "bdv-net-udp" };
        _thread.Start();
    }

    private void ReceiveLoop()
    {
        var sa = new SocketAddress(_socket.AddressFamily);
        var scratch = new byte[MaxDatagramSize];   // receives what the full ring must drop
        while (_running)
        {
            try
            {
                if (!_socket.Poll(100_000, SelectMode.SelectRead))
                    continue;
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { if (!_running) return; Interlocked.Increment(ref _recvErrors); Thread.Sleep(1); continue; }
            // drain what is there
            while (_running)
            {
                int avail;
                try
                {
                    avail = _socket.Available;
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { break; }
                if (avail <= 0)
                    break;
                byte[]? buf = _queue.BeginWrite();
                byte[] target = buf ?? scratch;
                int n;
                try
                {
                    n = _socket.ReceiveFrom(target, SocketFlags.None, sa);
                }
                catch (ObjectDisposedException) { return; }
                catch (SocketException)
                {
                    // oversized datagram (MessageSize), ICMP reset on some platforms: drop it and go on
                    if (!_running)
                        return;
                    Interlocked.Increment(ref _recvErrors);
                    continue;
                }
                if (buf == null)
                {
                    Interlocked.Increment(ref _dropped);
                    continue;
                }
                var from = NetAddress.FromSocketAddress(sa);
                if (!from.IsValid)
                {
                    Interlocked.Increment(ref _recvErrors);
                    continue;
                }
                _queue.CommitWrite(n, from);
                Interlocked.Increment(ref _in);
            }
        }
    }

    public void Send(in NetAddress to, ReadOnlySpan<byte> datagram)
    {
        if (!_running)
            return;
        if (!_sendAddrs.TryGetValue(to, out var sa))
        {
            if (!to.IsIP)
            {
                SendErrors++;
                return;
            }
            if (_sendAddrs.Count > 4096)
                _sendAddrs.Clear();
            var ip = to.ToIPAddress();
            if (_v6 && ip.AddressFamily == AddressFamily.InterNetwork)
                ip = ip.MapToIPv6();
            else if (!_v6 && ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                SendErrors++;
                return;
            }
            sa = new IPEndPoint(ip, to.Port).Serialize();
            _sendAddrs[to] = sa;
        }
        try
        {
            _socket.SendTo(datagram, SocketFlags.None, sa);
            DatagramsOut++;
            BytesOut += datagram.Length;
        }
        catch (SocketException) { SendErrors++; }
        catch (ObjectDisposedException) { SendErrors++; }
    }

    public bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> datagram) => _queue.TryReceive(out from, out datagram);

    /// <summary>Datagrams waiting for the main thread.</summary>
    public int Pending => _queue.Count;
    /// <summary>Receive buffers allocated so far: the high-water mark of datagrams waiting at once (× MaxDatagramSize bytes).</summary>
    public int BuffersAllocated => _queue.BuffersAllocated;

    public void Dispose()
    {
        if (!_running)
            return;
        _running = false;
        try
        {
            _socket.Close();
        }
        catch { }
        if (Thread.CurrentThread != _thread)
            _thread.Join(500);
    }

    public override string ToString() => $"UdpTransport {LocalAddress}";
}
