// [net] Input commands with sequence numbers for prediction and reconciliation: the client numbers and sends its inputs
// (each one repeated in the next sends, so a lost packet costs nothing), the host processes them in order and echoes the
// last one in that client's snapshots; the client replays the inputs the host had not processed yet.
namespace BdvEngine.Net;

/// <summary>[net] The message that carries a client's latest inputs (the newest last). Register it for your input type:
/// <c>registry.Register&lt;NetInputBatch&lt;MoveInput&gt;&gt;(id, NetChannel.Unreliable)</c>.</summary>
public struct NetInputBatch<T> : INetMessage where T : struct, INetMessage
{
    public const int Capacity = 4;
    /// <summary>The sequence of the newest input in the batch.</summary>
    public uint Last;
    public int Count;
    public T I0, I1, I2, I3;

    public readonly T Get(int i) => i switch { 0 => I0, 1 => I1, 2 => I2, _ => I3 };
    public void Set(int i, in T v)
    {
        switch (i)
        {
            case 0:
                I0 = v;
                break;
            case 1:
                I1 = v;
                break;
            case 2:
                I2 = v;
                break;
            default:
                I3 = v;
                break;
        }
    }

    public void Write(ref NetWriter w)
    {
        w.WriteVarUInt(Last);
        w.WriteByte((byte)Count);
        for (int i = 0; i < Count; i++)
        {
            var v = Get(i);
            v.Write(ref w);
        }
    }

    public void Read(ref NetReader r)
    {
        Last = (uint)r.ReadVarUInt();
        Count = r.ReadByte();
        if (Count > Capacity)
        {
            r.Fail();
            Count = 0;
            return;
        }
        for (int i = 0; i < Count; i++)
        {
            T v = default;
            v.Read(ref r);
            Set(i, v);
        }
    }
}

/// <summary>Host: one input to process (in sequence order per player).</summary>
public delegate void NetInputHandler<T>(NetPlayer from, uint seq, ref T input);

/// <summary>
/// [net] An input stream for prediction.
/// <code>
/// registry.Register&lt;NetInputBatch&lt;MoveInput&gt;&gt;(20, NetChannel.Unreliable);
/// var inputs = new NetInputStream&lt;MoveInput&gt;(session);
/// inputs.Bind(repl);                                          // echo + acknowledge through the replication's snapshots
/// // host: apply each input to the player's authoritative object
/// inputs.Process = (NetPlayer p, uint seq, ref MoveInput m) => Move(PriestOf(p), m);
/// // client, each fixed step: predict locally and send
/// var m = new MoveInput { Dir = stick, Dt = dt }; inputs.Push(in m); Move(myPriest, m);
/// // client: on the host's state, reset and replay what the host has not processed yet
/// repl.Reconcile = (obj, words, ack) => { Reset(obj, words); for (int i = 0; i &lt; inputs.PendingCount; i++) Move(obj, inputs.Pending(i)); };
/// </code>
/// </summary>
public sealed class NetInputStream<T> where T : struct, INetMessage
{
    private const int Ring = 128;
    private readonly NetSession _session;
    private readonly T[] _ring = new T[Ring];
    private readonly uint[] _seqs = new uint[Ring];
    private uint _next = 1;
    private uint _acked;
    private int _redundancy;
    private readonly Dictionary<int, uint> _processed = new();

    /// <summary>Host: processes one input of a player (sequence order; repeated ones are skipped).</summary>
    public NetInputHandler<T>? Process
    {
        get; set;
    }

    public NetInputStream(NetSession session, int redundancy = 3)
    {
        _session = session;
        _redundancy = Math.Clamp(redundancy, 1, NetInputBatch<T>.Capacity);
        session.On<NetInputBatch<T>>(OnBatch);
        session.PlayerLeft += (p, _) => _processed.Remove(p.Id);
    }

    /// <summary>Echoes <see cref="LastProcessed"/> in each client's snapshots and acknowledges on clients.</summary>
    public void Bind(NetReplication repl)
    {
        repl.InputAckFor = LastProcessed;
        repl.InputAcked += Acknowledge;
    }

    // ── client ──

    /// <summary>Numbers an input, keeps it until acknowledged and sends it with the previous ones. Returns its sequence.</summary>
    public uint Push(in T input)
    {
        uint seq = _next++;
        int i = (int)(seq % Ring);
        _ring[i] = input;
        _seqs[i] = seq;
        var b = new NetInputBatch<T> { Last = seq };
        int n = (int)Math.Min(_redundancy, seq - _acked);
        n = Math.Min(n, Ring);
        for (int k = 0; k < n; k++)
        {
            uint s = seq - (uint)(n - 1 - k);
            b.Set(k, _ring[s % Ring]);
        }
        b.Count = n;
        if (_session.IsClient)
            _session.SendToHost(in b);
        return seq;
    }

    /// <summary>Client: the host processed every input up to <paramref name="seq"/>.</summary>
    public void Acknowledge(uint seq)
    {
        if (seq > _acked && seq < _next)
            _acked = seq;
    }

    public uint LastAcknowledged => _acked;
    /// <summary>Client: inputs sent and not yet processed by the host (oldest first): replay them after a reconcile.</summary>
    public int PendingCount => (int)Math.Min(_next - 1 - _acked, Ring);
    public ref readonly T Pending(int i) => ref _ring[(_acked + 1 + (uint)i) % Ring];
    public uint PendingSeq(int i) => _acked + 1 + (uint)i;

    // ── host ──

    public uint LastProcessed(NetPlayer p) => _processed.TryGetValue(p.Id, out var s) ? s : 0;

    private void OnBatch(NetPlayer from, ref NetInputBatch<T> b)
    {
        if (!_session.IsHost || b.Count <= 0)
            return;
        uint last = LastProcessed(from);
        uint first = b.Last - (uint)(b.Count - 1);
        for (int k = 0; k < b.Count; k++)
        {
            uint s = first + (uint)k;
            if (s <= last)
                continue;
            var v = b.Get(k);
            Process?.Invoke(from, s, ref v);
            last = s;
        }
        _processed[from.Id] = last;
    }
}
