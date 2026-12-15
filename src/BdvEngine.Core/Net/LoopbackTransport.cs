// [net] In-process transports for tests and two-instance runs in one process: a datagram loopback (LoopbackTransport) and a
// reliable message loopback shaped like a platform socket transport (LoopbackMessageTransport). Single-threaded: every endpoint
// of one LoopbackNetwork is used from the same thread.
using System.Buffers;

namespace BdvEngine.Net;

/// <summary>
/// [net] A set of in-process endpoints that can reach each other.
/// <code>
/// var net = new LoopbackNetwork();
/// var hostT = net.CreateEndpoint();            // datagrams (the session runs its channel layer)
/// var clientT = new NetSim(net.CreateEndpoint()) { LatencyMs = 40, Loss = 0.1 };
/// var msgT = net.CreateMessageEndpoint();      // reliable messages (the channel layer is bypassed)
/// </code>
/// </summary>
public sealed class LoopbackNetwork
{
    private readonly List<INetTransport?> _endpoints = new() { null };   // id 0 is never used

    public LoopbackTransport CreateEndpoint(int maxDatagram = 1500, int queueCapacity = 8192)
    {
        var t = new LoopbackTransport(this, NetAddress.Loopback(_endpoints.Count), maxDatagram, queueCapacity);
        _endpoints.Add(t);
        return t;
    }

    public LoopbackMessageTransport CreateMessageEndpoint(int maxMessage = 64 * 1024)
    {
        var t = new LoopbackMessageTransport(this, NetAddress.Loopback(_endpoints.Count), maxMessage);
        _endpoints.Add(t);
        return t;
    }

    internal INetTransport? Find(in NetAddress a)
        => a.Kind == NetAddressKind.Loopback && a.Lo < (ulong)_endpoints.Count ? _endpoints[(int)a.Lo] : null;

    internal void Remove(in NetAddress a)
    {
        if (Find(a) != null)
            _endpoints[(int)a.Lo] = null;
    }

    /// <summary>Tests: delivers a datagram to <paramref name="to"/> as if <paramref name="from"/> had sent it (spoofing,
    /// fuzzing). False when there is no such datagram endpoint or its queue is full.</summary>
    public bool Inject(in NetAddress from, in NetAddress to, ReadOnlySpan<byte> datagram)
        => Find(to) is LoopbackTransport t && t.Enqueue(from, datagram);
}

/// <summary>[net] An in-process datagram endpoint (perfect link; wrap it in <see cref="NetSim"/> for a bad one).</summary>
public sealed class LoopbackTransport : ITransport
{
    private readonly LoopbackNetwork _net;
    private readonly DatagramQueue _inbox;
    private bool _closed;

    public string Name => "loopback";
    public NetAddress LocalAddress
    {
        get;
    }
    public int MaxDatagramSize
    {
        get;
    }
    public long DatagramsOut
    {
        get; private set;
    }
    public long DatagramsIn
    {
        get; private set;
    }
    public long DatagramsDropped
    {
        get; private set;
    }

    internal LoopbackTransport(LoopbackNetwork net, NetAddress address, int maxDatagram, int queueCapacity)
    {
        _net = net;
        LocalAddress = address;
        MaxDatagramSize = maxDatagram;
        _inbox = new DatagramQueue(queueCapacity, maxDatagram);
    }

    internal bool Enqueue(in NetAddress from, ReadOnlySpan<byte> data)
    {
        if (_closed || !_inbox.TryEnqueue(from, data))
        {
            DatagramsDropped++;
            return false;
        }
        return true;
    }

    public void Send(in NetAddress to, ReadOnlySpan<byte> datagram)
    {
        if (_closed)
            return;
        DatagramsOut++;
        if (datagram.Length > MaxDatagramSize || _net.Find(to) is not LoopbackTransport dst)
        {
            DatagramsDropped++;
            return;
        }
        dst.Enqueue(LocalAddress, datagram);
    }

    public bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> datagram)
    {
        if (_inbox.TryReceive(out from, out datagram))
        {
            DatagramsIn++;
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        _closed = true;
        _net.Remove(LocalAddress);
    }
}

/// <summary>
/// [net] An in-process <see cref="IMessageTransport"/>: reliable, ordered, connection-aware — the shape of a platform socket
/// transport (relay, its own reliability), for tests of the path where the session's channel layer is bypassed. Messages over
/// <see cref="MaxMessageSize"/> are refused (the session splits big ones first).
/// </summary>
public sealed class LoopbackMessageTransport : IMessageTransport
{
    private readonly LoopbackNetwork _net;
    private readonly Queue<(NetAddress From, int Channel, byte[] Buf, int Len)> _inbox = new();
    private readonly Queue<(NetAddress Peer, NetTransportEvent Ev)> _events = new();
    private readonly HashSet<NetAddress> _peers = new();
    private byte[]? _current;
    private bool _closed;

    public string Name => "loopback-msg";
    public NetAddress LocalAddress
    {
        get;
    }
    public int MaxMessageSize
    {
        get;
    }
    public long MessagesOut
    {
        get; private set;
    }
    public long BytesOut
    {
        get; private set;
    }

    internal LoopbackMessageTransport(LoopbackNetwork net, NetAddress address, int maxMessage)
    {
        _net = net;
        LocalAddress = address;
        MaxMessageSize = maxMessage;
    }

    public void Connect(in NetAddress host)
    {
        if (_net.Find(host) is LoopbackMessageTransport dst && !dst._closed && _peers.Add(host))
        {
            dst._peers.Add(LocalAddress);
            dst._events.Enqueue((LocalAddress, NetTransportEvent.Connected));
        }
        else if (!_peers.Contains(host))
            _events.Enqueue((host, NetTransportEvent.Disconnected));
    }

    public void Send(in NetAddress to, NetDelivery delivery, int channel, ReadOnlySpan<byte> message)
    {
        if (_closed)
            return;
        if (message.Length > MaxMessageSize)
            throw new ArgumentException($"message of {message.Length} B > {MaxMessageSize} B");
        if (!_peers.Contains(to) || _net.Find(to) is not LoopbackMessageTransport dst || dst._closed)
            return;
        var buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, message.Length));
        message.CopyTo(buf);
        dst._inbox.Enqueue((LocalAddress, channel, buf, message.Length));
        MessagesOut++;
        BytesOut += message.Length;
    }

    public bool TryReceive(out NetAddress from, out int channel, out ReadOnlySpan<byte> message)
    {
        if (_current != null)
        {
            ArrayPool<byte>.Shared.Return(_current);
            _current = null;
        }
        if (!_inbox.TryDequeue(out var m))
        {
            from = default;
            channel = 0;
            message = default;
            return false;
        }
        _current = m.Buf;
        from = m.From;
        channel = m.Channel;
        message = new ReadOnlySpan<byte>(m.Buf, 0, m.Len);
        return true;
    }

    public bool TryPollEvent(out NetAddress peer, out NetTransportEvent ev)
    {
        if (_events.TryDequeue(out var e))
        {
            peer = e.Peer;
            ev = e.Ev;
            return true;
        }
        peer = default;
        ev = default;
        return false;
    }

    public void Disconnect(in NetAddress peer)
    {
        if (!_peers.Remove(peer))
            return;
        if (_net.Find(peer) is LoopbackMessageTransport dst && dst._peers.Remove(LocalAddress))
            dst._events.Enqueue((LocalAddress, NetTransportEvent.Disconnected));
    }

    public void Flush()
    {
    }

    public bool TryGetStats(in NetAddress peer, ref NetStats stats) => false;

    public void Dispose()
    {
        if (_closed)
            return;
        foreach (var p in _peers.ToArray())
            Disconnect(p);
        _closed = true;
        _net.Remove(LocalAddress);
    }
}
