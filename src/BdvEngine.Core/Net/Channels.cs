// [net] The channel layer's per-channel state for raw-datagram transports: reliable senders (a byte FIFO of queued messages
// plus a sliding window of in-flight fragments), unreliable senders (a per-frame queue), and the ordered / unordered receivers
// (out-of-order slots, duplicate filter, fragment reassembly). Driven by PacketLink; main thread only; allocation-free in
// steady state (buffers grow to a high-water mark and are kept).
using System.Buffers;
using System.Buffers.Binary;

namespace BdvEngine.Net;

/// <summary>A ring of bytes addressed by monotonic logical positions (power-of-two capacity): append at the tail, release from
/// the head, read anywhere in between (wrap handled by the copies). Grows by doubling; shrinks back when emptied after a
/// big transfer.</summary>
internal sealed class ByteFifo
{
    private const int InitialSize = 16 * 1024, ShrinkAbove = 1 << 20;
    private byte[] _buf = new byte[InitialSize];
    private int _mask = InitialSize - 1;
    private long _head, _tail;

    public long Head => _head;
    public long Tail => _tail;
    public long Count => _tail - _head;
    public int Capacity => _buf.Length;

    public void Append(ReadOnlySpan<byte> data)
    {
        Ensure(data.Length);
        Write(_tail, data);
        _tail += data.Length;
    }

    public void AppendInt32(int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        Append(b);
    }

    public int ReadInt32(long pos)
    {
        Span<byte> b = stackalloc byte[4];
        CopyOut(pos, b);
        return BinaryPrimitives.ReadInt32LittleEndian(b);
    }

    public void CopyOut(long pos, Span<byte> dst)
    {
        if (dst.Length == 0)
            return;
        int start = (int)(pos & _mask);
        int first = Math.Min(dst.Length, _buf.Length - start);
        _buf.AsSpan(start, first).CopyTo(dst);
        if (first < dst.Length)
            _buf.AsSpan(0, dst.Length - first).CopyTo(dst[first..]);
    }

    private void Write(long pos, ReadOnlySpan<byte> src)
    {
        if (src.Length == 0)
            return;
        int start = (int)(pos & _mask);
        int first = Math.Min(src.Length, _buf.Length - start);
        src[..first].CopyTo(_buf.AsSpan(start));
        if (first < src.Length)
            src[first..].CopyTo(_buf);
    }

    public void Release(long upTo)
    {
        if (upTo <= _head)
            return;
        _head = Math.Min(upTo, _tail);
        if (_head == _tail && _buf.Length > ShrinkAbove)
        {
            _buf = new byte[InitialSize];
            _mask = InitialSize - 1;
        }
    }

    private void Ensure(int n)
    {
        long need = _tail - _head + n;
        if (need <= _buf.Length)
            return;
        long size = _buf.Length;
        while (size < need)
            size *= 2;
        if (size > Array.MaxLength)
            throw new InvalidOperationException("net: reliable send queue over 1 GB");
        var nb = new byte[size];
        int nmask = (int)size - 1;
        long p = _head;
        while (p < _tail)
        {
            int os = (int)(p & _mask), ns = (int)(p & nmask);
            int len = (int)Math.Min(_tail - p, Math.Min(_buf.Length - os, nb.Length - ns));
            _buf.AsSpan(os, len).CopyTo(nb.AsSpan(ns));
            p += len;
        }
        _buf = nb;
        _mask = nmask;
    }
}

/// <summary>Sender of a reliable channel (ordered and unordered send the same way; only the receiver differs). Messages are
/// appended to the FIFO as [length][bytes]; fragments enter the window lazily (window = in-flight fragments), each referencing
/// its bytes in the FIFO (no copy until it goes into a packet). A fragment is sent again when its RTO expires (×1, ×1.5, ×2 …
/// per attempt, at most 1 s: a game wants the tail short, and the bandwidth cap bounds the cost); the FIFO is released as the window's base advances past a message's last fragment.</summary>
internal sealed class ReliableSender
{
    public readonly int Channel;
    private readonly ByteFifo _fifo = new();
    private struct Entry
    {
        public long Pos, MsgEnd;
        public double LastSent;
        public int Len;
        public ushort Seq, FragIndex, FragCount;
        public byte SendCount;
        public bool InUse, Acked;
    }
    private readonly Entry[] _win;
    private readonly int _mask, _window, _frag;
    private ushort _base, _next, _scan;
    private long _assignPos;
    private int _assignFrag;

    public ReliableSender(int channel, int window, int fragSize)
    {
        Channel = channel;
        _window = window;
        _mask = window - 1;
        _frag = fragSize;
        _win = new Entry[window];
    }

    public long PendingBytes => _fifo.Count;
    public int InFlight => (ushort)(_next - _base);
    public bool Idle => _base == _next && _assignPos >= _fifo.Tail;

    public void Enqueue(ReadOnlySpan<byte> msg)
    {
        _fifo.AppendInt32(msg.Length);
        _fifo.Append(msg);
    }

    /// <summary>Moves queued fragments into the window while it has room.</summary>
    public void FillWindow()
    {
        while ((ushort)(_next - _base) < _window && _assignPos < _fifo.Tail)
        {
            int len = _fifo.ReadInt32(_assignPos);
            long data = _assignPos + 4;
            int count = len <= _frag ? 1 : (len + _frag - 1) / _frag;
            int off = _assignFrag * _frag;
            ref var e = ref _win[_next & _mask];
            e.Seq = _next;
            e.InUse = true;
            e.Acked = false;
            e.SendCount = 0;
            e.LastSent = 0;
            e.Pos = data + off;
            e.Len = Math.Min(_frag, len - off);
            e.FragIndex = (ushort)_assignFrag;
            e.FragCount = (ushort)count;
            e.MsgEnd = data + len;
            _next++;
            if (++_assignFrag >= count)
            {
                _assignFrag = 0;
                _assignPos = data + len;
            }
        }
    }

    public void BeginFlush() => _scan = _base;

    /// <summary>Writes the fragments that are due (never sent, or RTO expired) into the link's packet, oldest first, until the
    /// packet is full. Resumes where it stopped on the next packet of the same flush.</summary>
    public void WriteDue(PacketLink link, double now, double rto, double maxRto)
    {
        while (_scan != _next)
        {
            ref var e = ref _win[_scan & _mask];
            if (!e.Acked)
            {
                if (e.SendCount > 0)
                {
                    double wait = rto * (1 + 0.5 * (e.SendCount - 1));   // gentle back-off: the bandwidth cap bounds the cost
                    if (wait > maxRto)
                        wait = maxRto;
                    if (now - e.LastSent < wait)
                    {
                        _scan++;
                        continue;
                    }
                }
                int off = link.ReserveFrame(Channel, true, e.Seq, e.FragCount > 1, e.FragIndex, e.FragCount, e.Len);
                if (off < 0)
                    return;   // packet full: the next packet continues here
                _fifo.CopyOut(e.Pos, link.Packet.AsSpan(off, e.Len));
                link.AddRef(Channel, e.Seq);
                if (e.SendCount > 0)
                    link.CountResend();
                if (e.SendCount < 255)
                    e.SendCount++;
                e.LastSent = now;
            }
            _scan++;
        }
    }

    public void OnAcked(ushort seq)
    {
        ref var e = ref _win[seq & _mask];
        if (!e.InUse || e.Seq != seq || e.Acked)
            return;
        e.Acked = true;
        while (_base != _next)
        {
            ref var b = ref _win[_base & _mask];
            if (!b.Acked)
                break;
            if (b.FragIndex == b.FragCount - 1)
                _fifo.Release(b.MsgEnd);
            b.InUse = false;
            _base++;
        }
    }
}

/// <summary>Sender of an unreliable channel: this frame's messages, packed by the next flush; whatever the bandwidth cap leaves
/// over is dropped (stale next frame). Sequenced channels number each message.</summary>
internal sealed class UnreliableSender
{
    public readonly int Channel;
    public readonly bool Sequenced;
    private byte[] _data = new byte[4096];
    private int _dataLen;
    private int[] _offs = new int[64], _lens = new int[64];
    private ushort[] _seqs = new ushort[64];
    private uint[] _tokens = new uint[64];   // delivery-tracking token per message (0 = untracked)
    private int _count, _read;
    private ushort _nextSeq;

    public UnreliableSender(int channel, bool sequenced)
    {
        Channel = channel;
        Sequenced = sequenced;
    }

    public void Enqueue(ReadOnlySpan<byte> msg, uint token = 0)
    {
        if (_count == _offs.Length)
        {
            Array.Resize(ref _offs, _count * 2);
            Array.Resize(ref _lens, _count * 2);
            Array.Resize(ref _seqs, _count * 2);
            Array.Resize(ref _tokens, _count * 2);
        }
        _tokens[_count] = token;
        if (_dataLen + msg.Length > _data.Length)
            Array.Resize(ref _data, Math.Max(_data.Length * 2, _dataLen + msg.Length));
        msg.CopyTo(_data.AsSpan(_dataLen));
        _offs[_count] = _dataLen;
        _lens[_count] = msg.Length;
        _seqs[_count] = _nextSeq++;
        _dataLen += msg.Length;
        _count++;
    }

    public void WriteInto(PacketLink link)
    {
        while (_read < _count)
        {
            int len = _lens[_read];
            int off = link.ReserveFrame(Channel, Sequenced, _seqs[_read], false, 0, 1, len);
            if (off < 0)
                return;
            _data.AsSpan(_offs[_read], len).CopyTo(link.Packet.AsSpan(off));
            if (_tokens[_read] != 0)
                link.AddToken(_tokens[_read]);
            _read++;
        }
    }

    /// <summary>Clears the frame's queue; returns how many messages were never sent (tracked ones are reported lost).</summary>
    public int Clear(PacketLink link)
    {
        int dropped = _count - _read;
        for (int i = _read; i < _count; i++)
        if (_tokens[i] != 0)
            link.TokenLost(_tokens[i]);
        _count = 0;
        _read = 0;
        _dataLen = 0;
        return dropped;
    }
}

/// <summary>Receiver of a reliable-ordered channel: delivers in sequence; out-of-order fragments wait in window slots (buffers
/// from a pool: as many as ever waited at once); fragments are appended to the reassembly buffer in order.</summary>
internal sealed class OrderedReceiver
{
    private struct Slot
    {
        public byte[]? Buf; public int Len; public ushort Seq, FragIndex, FragCount; public bool Present;
    }
    private readonly Slot[] _slots;
    private readonly int _mask, _window, _frag, _maxMsg;
    private ushort _expected;
    private byte[]? _asm;
    private int _asmLen, _asmCount, _asmNext;
    private readonly Stack<byte[]> _pool = new();   // out-of-order buffers: as many as were ever waiting at once

    public OrderedReceiver(int window, int frag, int maxMsg)
    {
        _slots = new Slot[window];
        _mask = window - 1;
        _window = window;
        _frag = frag;
        _maxMsg = maxMsg;
    }

    /// <summary>False: the stream is corrupt (the connection is dropped).</summary>
    public bool OnFrame(NetConnection c, int ch, ushort seq, int fi, int fc, ReadOnlySpan<byte> payload)
    {
        int d = (short)(seq - _expected);
        if (d < 0 || d >= _window)
            return true;   // duplicate / outside the window (dropped; never acked twice into harm)
        if (d == 0)
        {
            if (!Deliver(c, ch, fi, fc, payload))
                return false;
            _expected++;
            while (c.State != NetConnectionState.Disconnected)
            {
                ref var s = ref _slots[_expected & _mask];
                if (!s.Present || s.Seq != _expected)
                    break;
                s.Present = false;
                var held = s.Buf!;
                s.Buf = null;
                bool ok = Deliver(c, ch, s.FragIndex, s.FragCount, new ReadOnlySpan<byte>(held, 0, s.Len));
                _pool.Push(held);
                if (!ok)
                    return false;
                _expected++;
            }
            return true;
        }
        ref var slot = ref _slots[seq & _mask];
        if (slot.Present && slot.Seq == seq)
            return true;
        slot.Buf ??= _pool.Count > 0 ? _pool.Pop() : new byte[_frag];
        payload.CopyTo(slot.Buf);
        slot.Len = payload.Length;
        slot.Seq = seq;
        slot.FragIndex = (ushort)fi;
        slot.FragCount = (ushort)fc;
        slot.Present = true;
        return true;
    }

    private bool Deliver(NetConnection c, int ch, int fi, int fc, ReadOnlySpan<byte> payload)
    {
        if (fc <= 1)
        {
            if (_asm != null)
                return false;   // a whole message inside a fragmented one
            c.Deliver(ch, payload);
            return true;
        }
        if (fi == 0)
        {
            if (_asm != null || (long)fc * _frag > (long)_maxMsg + _frag)
                return false;
            _asm = ArrayPool<byte>.Shared.Rent(fc * _frag);
            _asmLen = 0;
            _asmCount = fc;
            _asmNext = 0;
        }
        if (_asm == null || fi != _asmNext || fc != _asmCount)
            return false;
        payload.CopyTo(_asm.AsSpan(_asmLen));
        _asmLen += payload.Length;
        _asmNext++;
        if (_asmNext == _asmCount)
        {
            var buf = _asm;
            _asm = null;
            c.Deliver(ch, buf.AsSpan(0, _asmLen));
            ArrayPool<byte>.Shared.Return(buf);
        }
        return true;
    }

    public void Dispose()
    {
        if (_asm != null)
        {
            ArrayPool<byte>.Shared.Return(_asm);
            _asm = null;
        }
    }
}

/// <summary>Receiver of a reliable-unordered channel: delivers on first arrival; a received-bit window (with each slot's
/// sequence) filters duplicates; fragments of one message gather in a reassembly group keyed by the message's first sequence
/// (fragment i lands at offset i × fragment size) and the whole is delivered when the last one is in.</summary>
internal sealed class UnorderedReceiver
{
    private readonly bool[] _got;
    private readonly ushort[] _gotSeq;
    private readonly int _mask, _window, _frag, _maxMsg;
    private ushort _base;
    private sealed class Group
    {
        public ushort First; public int Count, Got, LastLen; public byte[]? Buf;
    }
    private readonly List<Group> _groups = new();
    private readonly Stack<Group> _free = new();

    public UnorderedReceiver(int window, int frag, int maxMsg)
    {
        _got = new bool[window];
        _gotSeq = new ushort[window];
        _mask = window - 1;
        _window = window;
        _frag = frag;
        _maxMsg = maxMsg;
    }

    public bool OnFrame(NetConnection c, int ch, ushort seq, int fi, int fc, ReadOnlySpan<byte> payload)
    {
        int d = (short)(seq - _base);
        if (d < 0 || d >= _window)
            return true;
        int i = seq & _mask;
        if (_got[i] && _gotSeq[i] == seq)
            return true;
        _got[i] = true;
        _gotSeq[i] = seq;
        bool ok = Deliver(c, ch, seq, fi, fc, payload);
        while (true)
        {
            int b = _base & _mask;
            if (!_got[b] || _gotSeq[b] != _base)
                break;
            _got[b] = false;
            _base++;
        }
        return ok;
    }

    private bool Deliver(NetConnection c, int ch, ushort seq, int fi, int fc, ReadOnlySpan<byte> payload)
    {
        if (fc <= 1)
        {
            c.Deliver(ch, payload);
            return true;
        }
        ushort first = (ushort)(seq - fi);
        Group? g = null;
        int gi = -1;
        for (int k = 0; k < _groups.Count; k++)
        if (_groups[k].First == first)
        {
            g = _groups[k];
            gi = k;
            break;
        }
        if (g == null)
        {
            if ((long)fc * _frag > (long)_maxMsg + _frag || _groups.Count >= _window)
                return false;
            g = _free.Count > 0 ? _free.Pop() : new Group();
            g.First = first;
            g.Count = fc;
            g.Got = 0;
            g.LastLen = -1;
            g.Buf = ArrayPool<byte>.Shared.Rent(fc * _frag);
            gi = _groups.Count;
            _groups.Add(g);
        }
        else if (g.Count != fc)
            return false;
        payload.CopyTo(g.Buf.AsSpan(fi * _frag));
        if (fi == fc - 1)
            g.LastLen = payload.Length;
        if (++g.Got == g.Count)
        {
            var buf = g.Buf!;
            int total = (g.Count - 1) * _frag + g.LastLen;
            g.Buf = null;
            _groups.RemoveAt(gi);
            _free.Push(g);
            c.Deliver(ch, buf.AsSpan(0, total));
            ArrayPool<byte>.Shared.Return(buf);
        }
        return true;
    }

    public void Dispose()
    {
        foreach (var g in _groups)
        if (g.Buf != null)
        {
            ArrayPool<byte>.Shared.Return(g.Buf);
            g.Buf = null;
        }
        _groups.Clear();
    }
}
