// [net] NetSim: a datagram transport wrapper that makes the link bad on purpose — latency, jitter, loss, duplication,
// reordering — with settable parameters (tests, the dev panel's sliders). Deterministic for a seed and a clock.
using System.Diagnostics;

namespace BdvEngine.Net;

/// <summary>
/// [net] Wraps an <see cref="ITransport"/> and impairs what goes through it, in both directions by default
/// (<see cref="Outgoing"/>, <see cref="Incoming"/>).
/// <code>
/// var sim = new NetSim(UdpTransport.Bind()) { LatencyMs = 60, JitterMs = 20, Loss = 0.05 };
/// var session = new NetSession(sim, registry, config);
/// sim.Loss = 0.3;                                  // any time (a dev-panel slider)
/// </code>
/// <para>Each datagram: dropped with probability <see cref="Loss"/>; otherwise delivered after <see cref="LatencyMs"/> +
/// uniform [0, <see cref="JitterMs"/>] (+ <see cref="ReorderDelayMs"/> with probability <see cref="Reorder"/>, so later
/// datagrams overtake it), and a second copy with probability <see cref="Duplicate"/> (its own delay). Delayed datagrams wait
/// in a priority queue and are released by <see cref="TryReceive"/> / <see cref="Send"/> / <see cref="Pump"/> calls once due —
/// the session calls TryReceive every frame. Buffers are pooled. Time comes from <see cref="Clock"/> (seconds), so a test can
/// run on simulated time.</para>
/// </summary>
public sealed class NetSim : ITransport
{
    private readonly ITransport _inner;
    private Random _rng;
    private struct Pkt
    {
        public byte[] Buf; public int Len; public NetAddress Addr;
    }
    private Pkt[] _store = new Pkt[256];
    private readonly Stack<int> _free = new();
    private int _storeCount;
    private readonly PriorityQueue<int, (double Due, long Order)> _out = new(), _in = new();
    private long _order;
    private int _current = -1;

    public ITransport Inner => _inner;
    public string Name => "sim(" + _inner.Name + ")";
    public NetAddress LocalAddress => _inner.LocalAddress;
    public int MaxDatagramSize => _inner.MaxDatagramSize;

    /// <summary>One-way delay added to each datagram, ms (each direction that is simulated).</summary>
    public double LatencyMs
    {
        get; set;
    }
    /// <summary>Extra delay, uniform in [0, JitterMs].</summary>
    public double JitterMs
    {
        get; set;
    }
    /// <summary>Probability a datagram is lost, 0..1.</summary>
    public double Loss
    {
        get; set;
    }
    /// <summary>Probability a datagram is delivered twice, 0..1.</summary>
    public double Duplicate
    {
        get; set;
    }
    /// <summary>Probability a datagram is held back by <see cref="ReorderDelayMs"/> (later ones overtake it), 0..1.</summary>
    public double Reorder
    {
        get; set;
    }
    public double ReorderDelayMs { get; set; } = 40;
    public bool Outgoing { get; set; } = true;
    public bool Incoming { get; set; } = true;
    /// <summary>Seconds; the default is a Stopwatch. Tests on simulated time set it to their clock.</summary>
    public Func<double> Clock { get; set; } = RealClock;

    /// <summary>Datagrams that went through the impairment (both directions), and what happened to them.</summary>
    public long Passed, Lost, Duplicated, Reordered, Delivered;

    private static readonly double s_tick = 1.0 / Stopwatch.Frequency;
    private static double RealClock() => Stopwatch.GetTimestamp() * s_tick;

    public NetSim(ITransport inner, int seed = 1)
    {
        _inner = inner;
        _rng = new Random(seed);
    }

    public void Reseed(int seed) => _rng = new Random(seed);

    /// <summary>Sets every impairment at once.</summary>
    public NetSim Set(double latencyMs = 0, double jitterMs = 0, double loss = 0, double duplicate = 0, double reorder = 0)
    {
        LatencyMs = latencyMs;
        JitterMs = jitterMs;
        Loss = loss;
        Duplicate = duplicate;
        Reorder = reorder;
        return this;
    }

    private bool Impaired => Loss > 0 || Duplicate > 0 || Reorder > 0 || LatencyMs > 0 || JitterMs > 0;

    /// <summary>Datagrams held back right now (both directions).</summary>
    public int InFlight => _out.Count + _in.Count;
    /// <summary>[wyrdmark-netzones] Datagram buffers made so far (pooled: the peak of datagrams held at once).</summary>
    public int StoredBuffers => _storeCount;

    public void Send(in NetAddress to, ReadOnlySpan<byte> datagram)
    {
        double now = Clock();
        Pump(now);
        if (!Outgoing || (!Impaired && _out.Count == 0))
        {
            _inner.Send(to, datagram);
            return;
        }
        Schedule(_out, to, datagram, now);
    }

    public bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> datagram)
    {
        double now = Clock();
        if (_current >= 0)
        {
            Release(_current);
            _current = -1;
        }
        Pump(now);
        while (_inner.TryReceive(out var f, out var d))
        {
            if (!Incoming || (!Impaired && _in.Count == 0))
            {
                from = f;
                datagram = d;
                Delivered++;
                return true;
            }
            Schedule(_in, f, d, now);
        }
        if (_in.TryPeek(out int idx, out var pr) && pr.Due <= now)
        {
            _in.Dequeue();
            _current = idx;
            ref var p = ref _store[idx];
            from = p.Addr;
            datagram = new ReadOnlySpan<byte>(p.Buf, 0, p.Len);
            Delivered++;
            return true;
        }
        from = default;
        datagram = default;
        return false;
    }

    /// <summary>Sends the outgoing datagrams that are due.</summary>
    public void Pump() => Pump(Clock());

    private void Pump(double now)
    {
        while (_out.TryPeek(out int idx, out var pr) && pr.Due <= now)
        {
            _out.Dequeue();
            ref var p = ref _store[idx];
            _inner.Send(p.Addr, new ReadOnlySpan<byte>(p.Buf, 0, p.Len));
            Delivered++;
            Release(idx);
        }
    }

    private void Schedule(PriorityQueue<int, (double, long)> q, in NetAddress addr, ReadOnlySpan<byte> data, double now)
    {
        Passed++;
        if (Loss > 0 && _rng.NextDouble() < Loss)
        {
            Lost++;
            return;
        }
        int copies = Duplicate > 0 && _rng.NextDouble() < Duplicate ? 2 : 1;
        if (copies == 2)
            Duplicated++;
        for (int c = 0; c < copies; c++)
        {
            double delay = LatencyMs + (JitterMs > 0 ? _rng.NextDouble() * JitterMs : 0);
            if (Reorder > 0 && _rng.NextDouble() < Reorder)
            {
                delay += ReorderDelayMs;
                Reordered++;
            }
            int idx = Store(addr, data);
            q.Enqueue(idx, (now + delay * 0.001, _order++));
        }
    }

    private int Store(in NetAddress addr, ReadOnlySpan<byte> data)
    {
        int idx;
        if (_free.Count > 0)
            idx = _free.Pop();
        else
        {
            if (_storeCount == _store.Length)
                Array.Resize(ref _store, _store.Length * 2);
            idx = _storeCount++;
        }
        ref var p = ref _store[idx];
        if (p.Buf == null || p.Buf.Length < data.Length)
            p.Buf = new byte[Math.Max(data.Length, 1500)];
        data.CopyTo(p.Buf);
        p.Len = data.Length;
        p.Addr = addr;
        return idx;
    }

    private void Release(int idx) => _free.Push(idx);

    public void Dispose() => _inner.Dispose();
}
