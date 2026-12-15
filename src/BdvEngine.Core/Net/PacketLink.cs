// [net] Links: what a NetConnection sends and receives through.
//   PacketLink  — raw-datagram transports: packets with sequence / ack / ack bitfield, framed messages on channels, RTT-based
//                 resend, fragmentation, a bandwidth cap, statistics.
//   MessageLink — message transports that are reliable themselves: the channel layer is bypassed; only messages larger than
//                 the transport's limit are split (in order), and sequenced channels get a sequence number.
using System.Buffers;
using System.Buffers.Binary;

namespace BdvEngine.Net;

internal abstract class NetLink
{
    protected readonly NetConnection Conn;
    protected NetLink(NetConnection conn)
    {
        Conn = conn;
    }
    /// <summary>Queues a whole message (wire id + body) on a channel. False: refused (too large for the channel).</summary>
    public abstract bool Enqueue(int channel, ReadOnlySpan<byte> message);
    /// <summary>End of frame: batch everything due into packets and send.</summary>
    public abstract void Flush(double now);
    /// <summary>Tells the peer the connection ends (or that its join was refused), best effort, now.</summary>
    public abstract void SendClose(bool reject, NetDisconnectReason reason, string? text);
    public abstract long PendingReliableBytes
    {
        get;
    }
    /// <summary>Unreliable messages can carry a token reported back as delivered (packet acknowledged) or lost.</summary>
    public virtual bool TracksDelivery => false;
    /// <summary>An unreliable message with a delivery token (non-zero). Links that cannot track send it untracked.</summary>
    public virtual bool EnqueueTracked(int channel, ReadOnlySpan<byte> message, uint token) => Enqueue(channel, message);
    /// <summary>Smoothed RTT in seconds (0 before the first sample).</summary>
    public abstract double RttSeconds
    {
        get;
    }
    public virtual void Dispose()
    {
    }
}

/// <summary>
/// Packet layout (little-endian):
/// <code>
/// header  u8 kind (0xB0 data, 0xB1 data with acks; | 0x02: late acks) · u32 salt · u16 seq · u16 ack · u32 ack bits (13 bytes)
/// [late]  u8 n · n × u16 seq: received packets the 32-bit field no longer covers when this packet is built (reordering)
/// Every received data packet is reported in at least two sent packets (field or late block), so one lost ack costs nothing.
/// frame   u8 channel | 0x20 fragment · [u16 msg seq: all but Unreliable] · [var index, var count: fragment] · var len · bytes
/// close   u8 kind (0xB4 reject, 0xB5 disconnect) · u32 salt · u8 reason · string text                (sent 3×)
/// </code>
/// The salt is the client's random connection id: packets of a stale connection (or a blind spoofer) are ignored, and a new
/// Hello from a known address with a new salt replaces the old connection. A packet is acknowledged by the next packet the
/// peer sends (ack = its newest received sequence, bit i = newest − 1 − i); the receiver sends an ack-only packet at the end of
/// any frame in which it received data, and at once after every 8 data packets in one drain, so a burst is acknowledged within
/// the 33-packet ack window. A received packet that the ack field no longer covers when the next packet is built (newer ones
/// overtook it by more than 32: reordering, jitter at high packet rates) is acknowledged explicitly in that packet's late-ack
/// block, so reordering does not cause spurious resends. Each sent packet records which
/// reliable fragments it carried; an ack marks them delivered.
/// </summary>
internal sealed class PacketLink : NetLink
{
    internal const byte KindData = 0xB0, KindDataAck = 0xB1, KindReject = 0xB4, KindDisconnect = 0xB5;
    /// <summary>Kind flag: a late-ack block (u8 n, n × u16 seq) follows the header.</summary>
    internal const byte LateFlag = 0x02;
    internal const int HeaderSize = 13;
    private const int RecentCap = 256, LatePerPacket = 24, ReportsPerPacket = 2;
    /// <summary>Data packets received in one drain before an ack-only packet goes out at once: every packet of a burst is then
    /// covered by ~4 ack packets (32-bit field / 8), so one lost ack costs nothing.</summary>
    private const int AckEvery = 8;
    private const int SentRing = 2048, RecvRing = 1024, RefRing = 1 << 15;
    private const double InitialRto = 0.25, MinRto = 0.04, MaxRto = 1.0;

    private readonly ITransport _t;
    private readonly NetConfig _cfg;
    internal readonly uint Salt;
    private readonly int _mtu, _frag, _channels, _maxFrags;
    private readonly NetDelivery[] _kind;
    private readonly UnreliableSender?[] _unrel;
    private readonly ReliableSender?[] _rel;
    private readonly UnreliableSender[] _unrelList;
    private readonly ReliableSender[] _relList;
    private readonly OrderedReceiver?[] _ord;
    private readonly UnorderedReceiver?[] _unord;
    private readonly ushort[] _seqLast;
    private readonly bool[] _seqHas;

    // send side
    private readonly byte[] _pkt;
    private int _pktLen, _pktFrames, _pktRefCount;
    private long _pktRefStart;
    private ushort _seq;
    private struct SentPacket
    {
        public double Time; public long RefStart, TokStart; public int RefCount, TokCount; public ushort Seq; public bool Used, Acked, AckOnly;
    }
    private const int TokRing = 1 << 14;
    private readonly uint[] _toks = new uint[TokRing];   // delivery tokens carried by sent packets
    private long _tokHead, _pktTokStart;
    private int _pktTokCount;
    private readonly SentPacket[] _sent = new SentPacket[SentRing];
    private readonly uint[] _refs = new uint[RefRing];
    private long _refHead;
    private ushort _lossScan;
    private int _rr;
    private double _tokens, _lastRefill;
    private bool _refillInit;
    private readonly double _burst;

    // receive side
    private readonly int[] _recvHist = new int[RecvRing];
    private ushort _remoteLatest;
    private bool _hasRemote;
    private bool _ackPending;
    private int _recvSinceAck;
    // data packets received and not yet reported in ReportsPerPacket sent packets: each send reports them through the 32-bit
    // field while it still covers them, else explicitly in the late-ack block
    private struct Recent
    {
        public ushort Seq; public byte Reported; public bool InBlock;
    }
    private readonly Recent[] _recent = new Recent[RecentCap];
    private int _recentCount;

    // round trip
    private double _srtt, _rttvar, _rto = InitialRto;
    private bool _hasRtt;

    // rates
    private double _rateStart = -1;
    private long _rBytesIn, _rBytesOut, _rPktIn, _rPktOut, _rResends;
    private int _winAcked, _winLost;

    public PacketLink(NetConnection conn, ITransport transport, NetConfig cfg, uint salt) : base(conn)
    {
        _t = transport;
        _cfg = cfg;
        Salt = salt;
        _mtu = Math.Min(cfg.Mtu, transport.MaxDatagramSize);
        _frag = cfg.FragmentSize;
        _maxFrags = cfg.MaxMessageSize / _frag + 2;
        _channels = cfg.ChannelCount;
        _kind = new NetDelivery[_channels];
        _unrel = new UnreliableSender?[_channels];
        _rel = new ReliableSender?[_channels];
        _ord = new OrderedReceiver?[_channels];
        _unord = new UnorderedReceiver?[_channels];
        _seqLast = new ushort[_channels];
        _seqHas = new bool[_channels];
        var ul = new List<UnreliableSender>();
        var rl = new List<ReliableSender>();
        for (int ch = 0; ch < _channels; ch++)
        {
            var k = _kind[ch] = cfg.DeliveryOf(ch);
            switch (k)
            {
                case NetDelivery.Unreliable:
                case NetDelivery.UnreliableSequenced:
                    ul.Add(_unrel[ch] = new UnreliableSender(ch, k == NetDelivery.UnreliableSequenced));
                    break;
                case NetDelivery.ReliableOrdered:
                    rl.Add(_rel[ch] = new ReliableSender(ch, cfg.ReliableWindow, _frag));
                    _ord[ch] = new OrderedReceiver(cfg.ReliableWindow, _frag, cfg.MaxMessageSize);
                    break;
                case NetDelivery.ReliableUnordered:
                    rl.Add(_rel[ch] = new ReliableSender(ch, cfg.ReliableWindow, _frag));
                    _unord[ch] = new UnorderedReceiver(cfg.ReliableWindow, _frag, cfg.MaxMessageSize);
                    break;
            }
        }
        _unrelList = ul.ToArray();
        _relList = rl.ToArray();
        _pkt = new byte[_mtu];
        Array.Fill(_recvHist, -1);
        _burst = Math.Max(cfg.BandwidthLimit * 0.05, 4.0 * _mtu);
    }

    private ref NetStats St => ref Conn._stats;
    internal byte[] Packet => _pkt;
    public override double RttSeconds => _hasRtt ? _srtt : 0;

    public override long PendingReliableBytes
    {
        get
        {
            long n = 0;
            foreach (var r in _relList)
                n += r.PendingBytes;
            return n;
        }
    }

    public override bool Enqueue(int channel, ReadOnlySpan<byte> msg)
    {
        if ((uint)channel >= (uint)_channels)
            return false;
        var rel = _rel[channel];
        if (rel != null)
        {
            if (msg.Length > _cfg.MaxMessageSize)
            {
                St.Oversize++;
                return false;
            }
            rel.Enqueue(msg);
        }
        else
        {
            if (msg.Length > _frag)
            {
                St.Oversize++;
                return false;
            }
            _unrel[channel]!.Enqueue(msg);
        }
        St.MessagesOut++;
        return true;
    }

    // ── packet building ──

    private void BeginPacket()
    {
        _pktLen = HeaderSize;
        _pktFrames = 0;
        _pktRefStart = _refHead;
        _pktRefCount = 0;
        _pktTokStart = _tokHead;
        _pktTokCount = 0;
        int n = 0;
        for (int i = 0; i < _recentCount; i++)
        {
            ref var e = ref _recent[i];
            e.InBlock = false;
            if (Covered(e.Seq) || n >= LatePerPacket)
                continue;
            BinaryPrimitives.WriteUInt16LittleEndian(_pkt.AsSpan(HeaderSize + 1 + 2 * n), e.Seq);
            e.InBlock = true;
            n++;
        }
        if (n > 0)
        {
            _pkt[HeaderSize] = (byte)n;
            _pktLen += 1 + 2 * n;
        }
        _pktLate = n;
    }
    private int _pktLate;
    private double _lastSend = double.NaN;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private bool Covered(ushort seq) => (ushort)(_remoteLatest - seq) <= 32;

    /// <summary>The packet is going out: every pending received packet it reports (field or block) counts one report.</summary>
    private void CommitReports()
    {
        int keep = 0;
        for (int i = 0; i < _recentCount; i++)
        {
            var e = _recent[i];
            if (e.InBlock || Covered(e.Seq))
                e.Reported++;
            e.InBlock = false;
            if (e.Reported < ReportsPerPacket)
                _recent[keep++] = e;
        }
        _recentCount = keep;
    }

    /// <summary>Writes a frame header; returns the payload offset in <see cref="Packet"/>, or −1 when it does not fit.</summary>
    internal int ReserveFrame(int ch, bool hasSeq, ushort seq, bool frag, int fi, int fc, int len)
    {
        int size = 1 + (hasSeq ? 2 : 0) + (frag ? NetWriter.VarUIntSize((ulong)fi) + NetWriter.VarUIntSize((ulong)fc) : 0)
                   + NetWriter.VarUIntSize((ulong)len) + len;
        if (_pktLen + size > _mtu)
            return -1;
        int p = _pktLen;
        _pkt[p++] = (byte)(ch | (frag ? 0x20 : 0));
        if (hasSeq)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(_pkt.AsSpan(p), seq);
            p += 2;
        }
        if (frag)
        {
            p = PutVar(_pkt, p, (uint)fi);
            p = PutVar(_pkt, p, (uint)fc);
        }
        p = PutVar(_pkt, p, (uint)len);
        _pktLen = p + len;
        _pktFrames++;
        return p;
    }

    internal void AddToken(uint token)
    {
        _toks[_tokHead & (TokRing - 1)] = token;
        _tokHead++;
        _pktTokCount++;
    }

    internal void TokenLost(uint token) => Conn.Session.OnTokenLost(Conn, token);

    public override bool TracksDelivery => true;

    public override bool EnqueueTracked(int channel, ReadOnlySpan<byte> msg, uint token)
    {
        if ((uint)channel >= (uint)_channels)
            return false;
        var u = _unrel[channel];
        if (u == null)
            return Enqueue(channel, msg);   // reliable: delivery is guaranteed, no token
        if (msg.Length > _frag)
        {
            St.Oversize++;
            return false;
        }
        u.Enqueue(msg, token);
        St.MessagesOut++;
        return true;
    }

    internal void AddRef(int ch, ushort seq)
    {
        _refs[_refHead & (RefRing - 1)] = (uint)(ch << 16) | seq;
        _refHead++;
        _pktRefCount++;
    }

    internal void CountResend() => St.Resends++;

    private static int PutVar(byte[] b, int p, uint v)
    {
        while (v >= 0x80)
        {
            b[p++] = (byte)(v | 0x80);
            v >>= 7;
        }
        b[p++] = (byte)v;
        return p;
    }

    private static bool GetVar(ReadOnlySpan<byte> d, ref int p, out int v)
    {
        v = 0;
        for (int shift = 0; shift < 28; shift += 7)
        {
            if (p >= d.Length)
                return false;
            byte b = d[p++];
            v |= (b & 0x7F) << shift;
            if (b < 0x80)
                return true;
        }
        return false;
    }

    private void SendPacket(double now, bool ackOnly)
    {
        ushort seq = _seq++;
        _pkt[0] = (byte)((_hasRemote ? KindDataAck : KindData) | (_pktLate > 0 ? LateFlag : 0));
        BinaryPrimitives.WriteUInt32LittleEndian(_pkt.AsSpan(1), Salt);
        BinaryPrimitives.WriteUInt16LittleEndian(_pkt.AsSpan(5), seq);
        BinaryPrimitives.WriteUInt16LittleEndian(_pkt.AsSpan(7), _remoteLatest);
        BinaryPrimitives.WriteUInt32LittleEndian(_pkt.AsSpan(9), _hasRemote ? AckBits() : 0);
        ref var rec = ref _sent[seq & (SentRing - 1)];
        rec.Seq = seq;
        rec.Used = true;
        rec.Acked = false;
        rec.AckOnly = ackOnly;
        rec.Time = now;
        rec.RefStart = _pktRefStart;
        rec.RefCount = _pktRefCount;
        rec.TokStart = _pktTokStart;
        rec.TokCount = _pktTokCount;
        _t.Send(Conn.Address, _pkt.AsSpan(0, _pktLen));
        St.BytesOut += _pktLen;
        St.PacketsOut++;
        _tokens -= _pktLen;
        _ackPending = false;
        _recvSinceAck = 0;
        _lastSend = now;
        if (_recentCount > 0)
            CommitReports();
    }

    private uint AckBits()
    {
        uint bits = 0;
        for (int i = 1; i <= 32; i++)
        {
            ushort s = (ushort)(_remoteLatest - i);
            if (_recvHist[s & (RecvRing - 1)] == s)
                bits |= 1u << (i - 1);
        }
        return bits;
    }

    private void SendAckOnly(double now)
    {
        BeginPacket();
        SendPacket(now, true);
    }

    public override void Flush(double now)
    {
        Refill(now);
        foreach (var r in _relList)
        {
            r.FillWindow();
            r.BeginFlush();
        }
        int rc = _relList.Length;
        bool capped = _cfg.BandwidthLimit > 0;
        while (!capped || _tokens > 0)
        {
            BeginPacket();
            foreach (var u in _unrelList)
                u.WriteInto(this);
            for (int k = 0; k < rc; k++)
                _relList[(k + _rr) % rc].WriteDue(this, now, _rto, MaxRto);
            if (_pktFrames == 0)
            {
                if (_pktLate == 0)
                    break;
                SendPacket(now, true);   // the late acks took the room the next fragment needs: send them alone, go on
                continue;
            }
            SendPacket(now, false);
            if (rc > 0)
                _rr = (_rr + 1) % rc;
        }
        // first report of this frame's arrivals now; a second one for last frame's next frame (not in the same burst)
        // [wyrdmark-netzones] with NetConfig.AckDelay, an ack-only packet goes only when no packet left for that long
        bool ackDue = _cfg.AckDelay <= 0 || double.IsNaN(_lastSend) || now - _lastSend >= _cfg.AckDelay;
        if ((_ackPending || (_recentCount > 0 && _lastSend != now)) && ackDue)
            SendAckOnly(now);
        foreach (var u in _unrelList)
            St.UnreliableDropped += u.Clear(this);
        ScanLoss(now);
        Rates(now);
    }

    private void Refill(double now)
    {
        if (_cfg.BandwidthLimit <= 0)
            return;
        if (!_refillInit)
        {
            _refillInit = true;
            _tokens = _burst;
            _lastRefill = now;
            return;
        }
        double dt = now - _lastRefill;
        if (dt > 0)
        {
            _tokens = Math.Min(_burst, _tokens + dt * _cfg.BandwidthLimit);
            _lastRefill = now;
        }
    }

    private void Rates(double now)
    {
        if (_rateStart < 0)
        {
            _rateStart = now;
            Snapshot();
            return;
        }
        double dt = now - _rateStart;
        if (dt < 1.0)
            return;
        ref var s = ref St;
        s.BytesInPerSec = (s.BytesIn - _rBytesIn) / dt;
        s.BytesOutPerSec = (s.BytesOut - _rBytesOut) / dt;
        s.PacketsInPerSec = (s.PacketsIn - _rPktIn) / dt;
        s.PacketsOutPerSec = (s.PacketsOut - _rPktOut) / dt;
        s.ResendsPerSec = (s.Resends - _rResends) / dt;
        s.Loss = _winLost + _winAcked > 0 ? (double)_winLost / (_winLost + _winAcked) : 0;
        _winLost = 0;
        _winAcked = 0;
        _rateStart = now;
        Snapshot();
    }

    private void Snapshot()
    {
        ref var s = ref St;
        _rBytesIn = s.BytesIn;
        _rBytesOut = s.BytesOut;
        _rPktIn = s.PacketsIn;
        _rPktOut = s.PacketsOut;
        _rResends = s.Resends;
    }

    // ── receiving ──

    internal static uint SaltOf(ReadOnlySpan<byte> d) => d.Length >= 5 ? BinaryPrimitives.ReadUInt32LittleEndian(d[1..]) : 0;

    private static bool ParseFrame(ReadOnlySpan<byte> d, ref int p, NetConfig cfg, int frag, int maxFrags,
        out int ch, out ushort seq, out int fi, out int fc, out int off, out int len)
    {
        ch = 0;
        seq = 0;
        fi = 0;
        fc = 1;
        off = 0;
        len = 0;
        if (p >= d.Length)
            return false;
        byte h = d[p++];
        ch = h & 0x1F;
        bool isFrag = (h & 0x20) != 0;
        if ((h & 0xC0) != 0 || ch >= cfg.ChannelCount)
            return false;
        var kind = cfg.DeliveryOf(ch);
        if (isFrag && !kind.IsReliable())
            return false;
        if (kind != NetDelivery.Unreliable)
        {
            if (p + 2 > d.Length)
                return false;
            seq = BinaryPrimitives.ReadUInt16LittleEndian(d[p..]);
            p += 2;
        }
        if (isFrag)
        {
            if (!GetVar(d, ref p, out fi) || !GetVar(d, ref p, out fc))
                return false;
            if (fc < 2 || fi >= fc || fc > maxFrags)
                return false;
        }
        if (!GetVar(d, ref p, out len))
            return false;
        if (len > frag || len > d.Length - p)
            return false;
        if (isFrag && fi < fc - 1 && len != frag)
            return false;
        off = p;
        p += len;
        return true;
    }

    /// <summary>A data packet whose frames include the first reliable-ordered message being a Hello: a join attempt.</summary>
    internal static bool LooksLikeHello(ReadOnlySpan<byte> d, NetConfig cfg)
    {
        if (d.Length < HeaderSize + 4 || (d[0] & ~(LateFlag | 1)) != KindData)
            return false;
        int start = HeaderSize;
        if ((d[0] & LateFlag) != 0)
            start += 1 + 2 * d[HeaderSize];
        if (start >= d.Length)
            return false;
        var body = d[start..];
        int p = 0, frag = cfg.FragmentSize, maxFrags = cfg.MaxMessageSize / frag + 2;
        while (p < body.Length)
        {
            if (!ParseFrame(body, ref p, cfg, frag, maxFrags, out int ch, out ushort seq, out _, out int fc, out int off, out int len))
                return false;
            if (ch == (int)NetChannel.ReliableOrdered && seq == 0 && fc == 1 && len > 0 && body[off] == NetSession.SysHello)
                return true;
        }
        return false;
    }

    public void OnDatagram(ReadOnlySpan<byte> d, double now)
    {
        ref var st = ref St;
        st.BytesIn += d.Length;
        st.PacketsIn++;
        byte kind = d[0];
        if (kind == KindReject || kind == KindDisconnect)
        {
            if (d.Length < 6 || SaltOf(d) != Salt)
            {
                st.Malformed++;
                return;
            }
            var r = new NetReader(d[5..]);
            var reason = (NetDisconnectReason)r.ReadByte();
            var text = r.ReadString(1024);
            if (r.Failed)
            {
                st.Malformed++;
                return;
            }
            Conn.Session.OnRemoteClose(Conn, kind == KindReject, reason, text);
            return;
        }
        if ((kind & ~(LateFlag | 1)) != KindData || d.Length < HeaderSize)
        {
            st.Malformed++;
            return;
        }
        if (SaltOf(d) != Salt)
        {
            st.StalePackets++;
            return;
        }
        ushort seq = BinaryPrimitives.ReadUInt16LittleEndian(d[5..]);
        ushort ack = BinaryPrimitives.ReadUInt16LittleEndian(d[7..]);
        uint bits = BinaryPrimitives.ReadUInt32LittleEndian(d[9..]);
        int start = HeaderSize, late = 0;
        if ((kind & LateFlag) != 0)
        {
            if (d.Length < HeaderSize + 1)
            {
                st.Malformed++;
                return;
            }
            late = d[HeaderSize];
            start += 1 + 2 * late;
            if (late == 0 || late > LatePerPacket || start > d.Length)
            {
                st.Malformed++;
                return;
            }
        }
        var body = d[start..];

        // validate every frame first: a malformed packet is dropped whole and not acknowledged (its reliable frames are resent)
        int p = 0, frames = 0;
        while (p < body.Length)
        {
            if (!ParseFrame(body, ref p, _cfg, _frag, _maxFrags, out _, out _, out _, out _, out _, out _))
            {
                st.Malformed++;
                return;
            }
            frames++;
        }

        Conn.LastReceiveTime = now;
        if ((kind & 1) != 0)
            ProcessAcks(ack, bits, now);
        for (int i = 0; i < late; i++)
        {
            ushort ls = BinaryPrimitives.ReadUInt16LittleEndian(d[(HeaderSize + 1 + 2 * i)..]);
            if ((short)(ushort)(_seq - 1 - ls) >= 0)
                OnPacketAcked(ls, now);
        }

        int hi = seq & (RecvRing - 1);
        if (_hasRemote)
        {
            int diff = (short)(seq - _remoteLatest);
            if (diff <= -RecvRing)
            {
                st.StalePackets++;
                return;
            }
            if (_recvHist[hi] == seq)
            {
                st.DuplicatePackets++;
                return;
            }
            if (diff > 0)
                _remoteLatest = seq;
        }
        else
        {
            _hasRemote = true;
            _remoteLatest = seq;
        }
        _recvHist[hi] = seq;
        if (frames == 0)
            return;   // ack-only: nothing to acknowledge back
        if (_recentCount < RecentCap)
            _recent[_recentCount++] = new Recent { Seq = seq };   // full: its resend covers it

        p = 0;
        while (p < body.Length)
        {
            ParseFrame(body, ref p, _cfg, _frag, _maxFrags, out int ch, out ushort ms, out int fi, out int fc, out int off, out int len);
            var payload = body.Slice(off, len);
            switch (_kind[ch])
            {
                case NetDelivery.Unreliable:
                    Conn.Deliver(ch, payload);
                    break;
                case NetDelivery.UnreliableSequenced:
                    if (_seqHas[ch] && (short)(ms - _seqLast[ch]) <= 0)
                    {
                        st.SequencedDropped++;
                        break;
                    }
                    _seqHas[ch] = true;
                    _seqLast[ch] = ms;
                    Conn.Deliver(ch, payload);
                    break;
                case NetDelivery.ReliableOrdered:
                    if (!_ord[ch]!.OnFrame(Conn, ch, ms, fi, fc, payload))
                    {
                        Conn.Fault();
                        return;
                    }
                    break;
                case NetDelivery.ReliableUnordered:
                    if (!_unord[ch]!.OnFrame(Conn, ch, ms, fi, fc, payload))
                    {
                        Conn.Fault();
                        return;
                    }
                    break;
            }
            if (Conn.State == NetConnectionState.Disconnected)
                return;
        }
        _ackPending = true;
        if (++_recvSinceAck >= AckEvery)
            SendAckOnly(now);
    }

    private void ProcessAcks(ushort ack, uint bits, double now)
    {
        if ((short)(ushort)(_seq - 1 - ack) < 0)
            return;   // acknowledges a packet never sent
        OnPacketAcked(ack, now);
        for (int i = 0; i < 32; i++)
            if ((bits & (1u << i)) != 0)
                OnPacketAcked((ushort)(ack - 1 - i), now);
    }

    /// <summary>Statistics: a data packet still unacknowledged max(0.5 s, 2 × RTO) after it was sent is lost (it or every
    /// ack covering it). Its fragments were resent on their own RTO already; this only counts.</summary>
    private void ScanLoss(double now)
    {
        double age = Math.Max(0.5, 2 * _rto);
        while (_lossScan != _seq)
        {
            ref var r = ref _sent[_lossScan & (SentRing - 1)];
            bool forced = (ushort)(_seq - _lossScan) >= SentRing - 64;   // about to be overwritten
            if (!forced && now - r.Time < age)
                break;
            if (r.Used && r.Seq == _lossScan && !r.Acked && !r.AckOnly)
            {
                St.PacketsLost++;
                _winLost++;
                if (r.TokCount > 0 && _tokHead - r.TokStart <= TokRing)
                    for (int k = 0; k < r.TokCount; k++)
                        Conn.Session.OnTokenLost(Conn, _toks[(r.TokStart + k) & (TokRing - 1)]);
            }
            _lossScan++;
        }
    }

    private void OnPacketAcked(ushort s, double now)
    {
        ref var r = ref _sent[s & (SentRing - 1)];
        if (!r.Used || r.Seq != s || r.Acked)
            return;
        r.Acked = true;
        if (!r.AckOnly)
        {
            RttSample(now - r.Time);
            St.PacketsAcked++;
            _winAcked++;
        }
        if (r.TokCount > 0 && _tokHead - r.TokStart <= TokRing)
            for (int k = 0; k < r.TokCount; k++)
                Conn.Session.OnTokenDelivered(Conn, _toks[(r.TokStart + k) & (TokRing - 1)]);
        if (r.RefCount == 0 || _refHead - r.RefStart > RefRing)
            return;
        for (int k = 0; k < r.RefCount; k++)
        {
            uint rf = _refs[(r.RefStart + k) & (RefRing - 1)];
            _rel[(int)(rf >> 16)]?.OnAcked((ushort)rf);
        }
    }

    private void RttSample(double r)
    {
        if (r < 0)
            return;
        ref var s = ref St;
        if (!_hasRtt)
        {
            _srtt = r;
            _rttvar = r / 2;
            _hasRtt = true;
        }
        else
        {
            _rttvar = 0.75 * _rttvar + 0.25 * Math.Abs(_srtt - r);
            _srtt = 0.875 * _srtt + 0.125 * r;
        }
        _rto = Math.Clamp(_srtt + Math.Max(0.01, 4 * _rttvar), MinRto, MaxRto);
        s.RttMs = _srtt * 1000;
        s.JitterMs = _rttvar * 1000;
        s.RtoMs = _rto * 1000;
        if (s.MinRttMs == 0 || r * 1000 < s.MinRttMs)
            s.MinRttMs = r * 1000;
    }

    public override void SendClose(bool reject, NetDisconnectReason reason, string? text)
    {
        Span<byte> b = stackalloc byte[600];
        b[0] = reject ? KindReject : KindDisconnect;
        BinaryPrimitives.WriteUInt32LittleEndian(b[1..], Salt);
        var w = new NetWriter(b[5..]);
        w.WriteByte((byte)reason);
        w.WriteString(text != null && text.Length > 160 ? text[..160] : text);
        int n = 5 + w.WrittenSpan.Length;
        for (int i = 0; i < 3; i++)
            _t.Send(Conn.Address, b[..n]);   // no acks for it: three copies
        St.PacketsOut += 3;
        St.BytesOut += 3 * n;
    }

    public override void Dispose()
    {
        foreach (var o in _ord)
            o?.Dispose();
        foreach (var u in _unord)
            u?.Dispose();
    }
}

/// <summary>
/// Link over an <see cref="IMessageTransport"/> (reliable itself). Each message gets a 1-byte header:
/// 0 whole · 1 sequenced (u16 seq follows; older than the newest delivered is dropped) · 2 first part of a large reliable
/// message (var total length follows) · 3 next part. Parts are cut at the transport's limit and rely on its per-channel order.
/// </summary>
internal sealed class MessageLink : NetLink
{
    private const byte Whole = 0, Sequenced = 1, First = 2, More = 3;
    private readonly IMessageTransport _t;
    private readonly NetConfig _cfg;
    private readonly int _max, _channels;
    private readonly byte[] _scratch;
    private readonly ushort[] _sendSeq, _recvSeq;
    private readonly bool[] _recvHas;
    private readonly byte[]?[] _asm;
    private readonly int[] _asmLen, _asmTotal;

    public MessageLink(NetConnection conn, IMessageTransport t, NetConfig cfg) : base(conn)
    {
        _t = t;
        _cfg = cfg;
        _max = t.MaxMessageSize;
        _channels = cfg.ChannelCount;
        if (_max < 64)
            throw new ArgumentException("message transport limit < 64 bytes");
        _scratch = new byte[_max];
        _sendSeq = new ushort[_channels];
        _recvSeq = new ushort[_channels];
        _recvHas = new bool[_channels];
        _asm = new byte[_channels][];
        _asmLen = new int[_channels];
        _asmTotal = new int[_channels];
    }

    private ref NetStats St => ref Conn._stats;
    public override long PendingReliableBytes => 0;
    public override double RttSeconds => Conn._stats.RttMs > 0 ? Conn._stats.RttMs / 1000 : 0;

    internal static bool LooksLikeHello(int channel, ReadOnlySpan<byte> m)
        => channel == (int)NetChannel.ReliableOrdered && m.Length >= 2 && m[0] == Whole && m[1] == NetSession.SysHello;

    public override bool Enqueue(int ch, ReadOnlySpan<byte> msg)
    {
        if ((uint)ch >= (uint)_channels)
            return false;
        var kind = _cfg.DeliveryOf(ch);
        if (!kind.IsReliable())
        {
            if (msg.Length > _cfg.MaxUnreliableSize || msg.Length + 3 > _max)
            {
                St.Oversize++;
                return false;
            }
            int n;
            if (kind == NetDelivery.UnreliableSequenced)
            {
                _scratch[0] = Sequenced;
                BinaryPrimitives.WriteUInt16LittleEndian(_scratch.AsSpan(1), _sendSeq[ch]++);
                msg.CopyTo(_scratch.AsSpan(3));
                n = 3 + msg.Length;
            }
            else
            {
                _scratch[0] = Whole;
                msg.CopyTo(_scratch.AsSpan(1));
                n = 1 + msg.Length;
            }
            Send(kind, ch, n);
        }
        else
        {
            if (msg.Length > _cfg.MaxMessageSize)
            {
                St.Oversize++;
                return false;
            }
            if (msg.Length + 1 <= _max)
            {
                _scratch[0] = Whole;
                msg.CopyTo(_scratch.AsSpan(1));
                Send(kind, ch, 1 + msg.Length);
            }
            else
            {
                _scratch[0] = First;
                int p = 1;
                ulong total = (ulong)msg.Length;
                while (total >= 0x80)
                {
                    _scratch[p++] = (byte)(total | 0x80);
                    total >>= 7;
                }
                _scratch[p++] = (byte)total;
                int take = _max - p;
                msg[..take].CopyTo(_scratch.AsSpan(p));
                Send(kind, ch, p + take);
                int off = take;
                while (off < msg.Length)
                {
                    take = Math.Min(_max - 1, msg.Length - off);
                    _scratch[0] = More;
                    msg.Slice(off, take).CopyTo(_scratch.AsSpan(1));
                    Send(kind, ch, 1 + take);
                    off += take;
                }
            }
        }
        St.MessagesOut++;
        return true;
    }

    private void Send(NetDelivery kind, int ch, int n)
    {
        _t.Send(Conn.Address, kind, ch, _scratch.AsSpan(0, n));
        St.PacketsOut++;
        St.BytesOut += n;
    }

    public void OnMessage(int ch, ReadOnlySpan<byte> m, double now)
    {
        ref var st = ref St;
        st.PacketsIn++;
        st.BytesIn += m.Length;
        if (m.Length < 1 || (uint)ch >= (uint)_channels)
        {
            st.Malformed++;
            return;
        }
        Conn.LastReceiveTime = now;
        switch (m[0])
        {
            case Whole:
                Conn.Deliver(ch, m[1..]);
                break;
            case Sequenced:
                {
                    if (m.Length < 3)
                    {
                        st.Malformed++;
                        return;
                    }
                    ushort s = BinaryPrimitives.ReadUInt16LittleEndian(m[1..]);
                    if (_recvHas[ch] && (short)(s - _recvSeq[ch]) <= 0)
                    {
                        st.SequencedDropped++;
                        return;
                    }
                    _recvHas[ch] = true;
                    _recvSeq[ch] = s;
                    Conn.Deliver(ch, m[3..]);
                    break;
                }
            case First:
                {
                    var r = new NetReader(m[1..]);
                    ulong total = r.ReadVarUInt();
                    if (r.Failed || _asm[ch] != null || total > (ulong)_cfg.MaxMessageSize)
                    {
                        Conn.Fault();
                        return;
                    }
                    var part = r.ReadToEnd();
                    if ((ulong)part.Length > total)
                    {
                        Conn.Fault();
                        return;
                    }
                    var buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, (int)total));
                    part.CopyTo(buf);
                    _asm[ch] = buf;
                    _asmLen[ch] = part.Length;
                    _asmTotal[ch] = (int)total;
                    Complete(ch);
                    break;
                }
            case More:
                {
                    var buf = _asm[ch];
                    if (buf == null || _asmLen[ch] + m.Length - 1 > _asmTotal[ch])
                    {
                        Conn.Fault();
                        return;
                    }
                    m[1..].CopyTo(buf.AsSpan(_asmLen[ch]));
                    _asmLen[ch] += m.Length - 1;
                    Complete(ch);
                    break;
                }
            default:
                st.Malformed++;
                break;
        }
    }

    private void Complete(int ch)
    {
        var buf = _asm[ch];
        if (buf == null || _asmLen[ch] < _asmTotal[ch])
            return;
        _asm[ch] = null;
        Conn.Deliver(ch, buf.AsSpan(0, _asmTotal[ch]));
        ArrayPool<byte>.Shared.Return(buf);
    }

    public override void Flush(double now) => _t.TryGetStats(Conn.Address, ref Conn._stats);

    public override void SendClose(bool reject, NetDisconnectReason reason, string? text)
    {
        Span<byte> b = stackalloc byte[600];
        var w = new NetWriter(b);
        w.WriteVarUInt(reject ? NetSession.SysReject : NetSession.SysDisconnect);
        w.WriteByte((byte)reason);
        w.WriteString(text != null && text.Length > 160 ? text[..160] : text);
        Enqueue((int)NetChannel.ReliableOrdered, w.WrittenSpan);
        _t.Flush();
        _t.Disconnect(Conn.Address);   // the transport lingers: what was sent is delivered
    }

    public override void Dispose()
    {
        for (int i = 0; i < _asm.Length; i++)
        if (_asm[i] != null)
        {
            ArrayPool<byte>.Shared.Return(_asm[i]!);
            _asm[i] = null;
        }
    }
}
