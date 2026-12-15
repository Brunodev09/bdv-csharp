// [net] Transport abstractions. Two shapes:
//   ITransport         — raw datagrams (UDP, the in-process loopback, NetSim): the session runs its own channel layer on top
//                        (acks, resends, ordering, fragmentation, bandwidth cap).
//   IMessageTransport  — a transport that is connection- and reliability-aware itself (a platform's networking sockets with a
//                        relay; added later in its own assembly): the session skips the channel layer and hands it whole
//                        messages tagged with the channel's delivery kind.
using System.Runtime.CompilerServices;

namespace BdvEngine.Net;

/// <summary>[net] What every transport has. The caller owns a transport (the session never disposes it).</summary>
public interface INetTransport : IDisposable
{
    string Name
    {
        get;
    }
    /// <summary>This end's address (a bound UDP port, a loopback id, a platform id).</summary>
    NetAddress LocalAddress
    {
        get;
    }
}

/// <summary>
/// [net] A datagram transport: unreliable, unordered, possibly duplicated, at most <see cref="MaxDatagramSize"/> bytes each.
/// <para>Threading: <see cref="Send"/> and <see cref="TryReceive"/> are called on the main thread only. A transport may receive
/// on its own thread (UDP does) and hand datagrams over through a lock-free queue.</para>
/// </summary>
public interface ITransport : INetTransport
{
    int MaxDatagramSize
    {
        get;
    }
    void Send(in NetAddress to, ReadOnlySpan<byte> datagram);
    /// <summary>The next received datagram. <paramref name="datagram"/> stays valid until the next call (zero-copy).</summary>
    bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> datagram);
}

public enum NetTransportEvent : byte
{
    /// <summary>A peer opened a connection to us (informational; the session waits for its Hello).</summary>
    Connected,
    /// <summary>The transport lost or closed the connection to a peer.</summary>
    Disconnected,
}

/// <summary>
/// [net] A message transport that is reliable itself. Contract:
/// <list type="bullet">
/// <item>Reliable deliveries (<see cref="NetDelivery.ReliableOrdered"/>, <see cref="NetDelivery.ReliableUnordered"/>) arrive exactly
/// once and, per channel, in send order (a transport may treat unordered as ordered). Unreliable ones at most once.</item>
/// <item>Messages up to <see cref="MaxMessageSize"/>; the session splits larger reliable messages itself.</item>
/// <item><see cref="Connect"/> opens the connection asynchronously: messages sent at once are queued until it is up. The host side
/// accepts incoming connections by itself; the session's handshake (game id, protocol, password, capacity) runs as messages.</item>
/// <item><see cref="Disconnect"/> delivers what was sent before it (linger), then closes.</item>
/// <item>Everything is called on the main thread; callbacks are pumped from <see cref="TryReceive"/> / <see cref="TryPollEvent"/>.</item>
/// </list>
/// </summary>
public interface IMessageTransport : INetTransport
{
    int MaxMessageSize
    {
        get;
    }
    void Connect(in NetAddress host);
    void Send(in NetAddress to, NetDelivery delivery, int channel, ReadOnlySpan<byte> message);
    /// <summary>The next received message; <paramref name="message"/> stays valid until the next call.</summary>
    bool TryReceive(out NetAddress from, out int channel, out ReadOnlySpan<byte> message);
    bool TryPollEvent(out NetAddress peer, out NetTransportEvent ev);
    void Disconnect(in NetAddress peer);
    /// <summary>End of frame: send what was batched.</summary>
    void Flush();
    /// <summary>Fills the transport's own measurements (RTT, loss, rates) for a peer; false when it has none.</summary>
    bool TryGetStats(in NetAddress peer, ref NetStats stats);
}

/// <summary>
/// [net] A bounded single-producer / single-consumer queue of datagrams, lock-free. The producer (a socket thread) receives
/// straight into a pooled buffer and publishes it; the consumer (the main thread) reads it in place and releases it — no copy,
/// no allocation in steady state. Buffers travel in a loop of two SPSC rings: the data ring (producer → consumer) and the free
/// ring (consumer → producer); the producer allocates a buffer only when the free ring is empty, so the buffers in existence
/// are the high-water mark of datagrams in flight, not the queue's capacity. Full: the producer drops (and counts).
/// </summary>
internal sealed class DatagramQueue
{
    private struct Slot
    {
        public byte[]? Buf; public int Len; public NetAddress From;
    }
    private readonly Slot[] _slots;
    private readonly int _mask;
    private readonly byte[]?[] _free;
    private readonly int _freeMask;
    private readonly int _bufSize;
    private long _head;       // data ring: consumer-owned
    private long _tail;       // data ring: producer-owned
    private long _freeHead;   // free ring: producer-owned (it takes buffers)
    private long _freeTail;   // free ring: consumer-owned (it returns them)
    private byte[]? _writing; // producer: the buffer handed out by BeginWrite
    private byte[]? _reading; // consumer: the buffer returned by the last TryReceive
    private int _allocated;

    public DatagramQueue(int capacity, int bufSize)
    {
        int n = 1;
        while (n < capacity)
            n <<= 1;
        _slots = new Slot[n];
        _mask = n - 1;
        _bufSize = bufSize;
        _free = new byte[n * 2][];
        _freeMask = n * 2 - 1;   // every buffer that can exist fits (≤ capacity + 2)
    }

    public int Capacity => _slots.Length;
    public int Count => (int)(Volatile.Read(ref _tail) - Volatile.Read(ref _head));
    /// <summary>Buffers allocated so far (the in-flight high-water mark).</summary>
    public int BuffersAllocated => Volatile.Read(ref _allocated);

    // ── producer ──

    /// <summary>The buffer to receive into, or null when the queue is full.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte[]? BeginWrite()
    {
        if (_writing != null)
            return _writing;
        if (_tail - Volatile.Read(ref _head) >= _slots.Length)
            return null;
        long fh = _freeHead;
        if (fh != Volatile.Read(ref _freeTail))
        {
            ref var f = ref _free[fh & _freeMask];
            _writing = f;
            f = null;
            Volatile.Write(ref _freeHead, fh + 1);
        }
        else
        {
            _writing = new byte[_bufSize];
            Interlocked.Increment(ref _allocated);
        }
        return _writing;
    }

    public void CommitWrite(int length, in NetAddress from)
    {
        long t = _tail;
        ref var s = ref _slots[t & _mask];
        s.Buf = _writing;
        s.Len = length;
        s.From = from;
        _writing = null;
        Volatile.Write(ref _tail, t + 1);   // release: the slot's contents are visible before the new tail
    }

    /// <summary>Copies a datagram in (single-threaded users: loopback). False when full.</summary>
    public bool TryEnqueue(in NetAddress from, ReadOnlySpan<byte> data)
    {
        if (data.Length > _bufSize)
            return false;
        var b = BeginWrite();
        if (b == null)
            return false;
        data.CopyTo(b);
        CommitWrite(data.Length, from);
        return true;
    }

    // ── consumer ──

    /// <summary>Releases the datagram returned by the previous call, then returns the next one in place.</summary>
    public bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> data)
    {
        if (_reading != null)
        {
            long ft = _freeTail;
            _free[ft & _freeMask] = _reading;
            _reading = null;
            Volatile.Write(ref _freeTail, ft + 1);
        }
        long h = _head;
        if (h == Volatile.Read(ref _tail))
        {
            from = default;
            data = default;
            return false;
        }   // acquire
        ref var s = ref _slots[h & _mask];
        from = s.From;
        _reading = s.Buf;
        s.Buf = null;
        data = new ReadOnlySpan<byte>(_reading, 0, s.Len);
        Volatile.Write(ref _head, h + 1);   // the slot is free; its buffer stays ours until the next call
        return true;
    }
}
