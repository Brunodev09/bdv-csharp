// [wyrdmark-netzones] NetReplication, authority hand-over and entity inputs: an object's authority (the peer that simulates
// it: the host or one client) moves to another peer WITHOUT a despawn / respawn — same net id, same client objects — with its
// state, its simulation blob (INetHandoverState) and the inputs sent to it that the old authority never processed. NetZones
// drives it from zone ownership; any game can call TransferAuthority itself. Doc: docs/native/netzones.md §2.
using System.Buffers;
using System.Numerics;

namespace BdvEngine.Net;

/// <summary>[wyrdmark-netzones] An input sent to an object's authority (a hit, a command): <paramref name="body"/> is the
/// sender's bytes, valid during the call.</summary>
public delegate void NetEntityInputHandler(NetIdentity target, NetPlayer from, ReadOnlySpan<byte> body);

/// <summary>[wyrdmark-netzones] Host-side relevancy filter that runs inside the parallel snapshot build (read-only there:
/// update its data on the main thread before <see cref="NetReplication.Update"/>). <see cref="NetZones"/> implements it from the
/// zones each client subscribed (its WorldStreamer residency).</summary>
public interface INetInterest
{
    /// <summary>May an object at <paramref name="position"/> be relevant to player <paramref name="playerId"/>? (Owned and
    /// always-relevant objects skip the filter.)</summary>
    bool IsRelevant(int playerId, Vector3 position);
}

public sealed partial class NetReplication
{
    public const ushort AuthMsg = NetMessageRegistry.EngineIdBase + 6;
    private const byte ARelease = 0, AGrant = 1, AOwner = 2, AInput = 3, AReleased = 10, ASubmit = 11, ABounce = 12;
    private const int HostAuthority = -1;

    /// <summary>[wyrdmark-netzones] The authority (this peer) gets an input sent to one of its objects (<see cref="SendInput"/>).</summary>
    public event NetEntityInputHandler? InputReceived;
    /// <summary>[wyrdmark-netzones] This peer gained (true) or lost (false) the authority over an object by a hand-over: start /
    /// stop simulating it.</summary>
    public event Action<NetIdentity, bool>? AuthorityChanged;
    /// <summary>[wyrdmark-netzones] Host: a hand-over finished (object, old authority, new authority; −1 = the host, a player id
    /// otherwise; forced = the old one vanished). Logs, the dev tab, tests.</summary>
    public event Action<NetIdentity, int, int, bool>? HandedOver;
    /// <summary>[wyrdmark-netzones] Host: an old authority that does not answer a release within this (s) is overruled (forced; it
    /// is told and stops when the news reaches it). One that left is overruled at once.</summary>
    public double HandoverTimeout { get; set; } = 3.0;
    /// <summary>[wyrdmark-netzones] Client: bytes per second it may spend on the objects it owns (zone creatures, its avatar).</summary>
    public int OwnedBytesPerSecond { get; set; } = 48 * 1024;
    /// <summary>[wyrdmark-netzones] Client: an owned object whose state did not change is sent again after this (s; loss repair).</summary>
    public double OwnedRefresh { get; set; } = 0.5;
    /// <summary>[wyrdmark-netzones] Client: zone-governed objects it simulates are sent at most this often (Hz; 0 = every tick) —
    /// creatures far from their owner need less than the owner's avatar (WYRDMARK's TS streams them at 10 Hz).</summary>
    public int GovernedOwnedRate
    {
        get; set;
    }
    /// <summary>[wyrdmark-netzones] Client: zone-governed objects farther than this (m) from its own avatar are sent
    /// ceil(d / OwnedRateDistance) times less often (at most 4×): the creatures near the players get the rate. 0 = off.</summary>
    public float OwnedRateDistance
    {
        get; set;
    }
    /// <summary>[wyrdmark-netzones] Host: beyond this distance from a client's focus (m) an object's updates go every
    /// ceil(d / RateDistance) ticks (at most <see cref="MaxRateDivisor"/>): far creatures at a few Hz, near ones at the full
    /// rate. 0 = every tick (the default).</summary>
    public float RateDistance
    {
        get; set;
    }
    public int MaxRateDivisor { get; set; } = 6;
    /// <summary>[wyrdmark-netzones] Host: relevancy filter (zones); null = radius only.</summary>
    public INetInterest? Interest
    {
        get; set;
    }
    /// <summary>[wyrdmark-netzones] Host: a client's snapshot budget this tick (bytes / s); null = <see cref="BytesPerSecondPerClient"/>.
    /// <see cref="NetZones"/> lowers it while zone resyncs stream.</summary>
    public Func<NetPlayer, int>? ClientBudget
    {
        get; set;
    }
    /// <summary>[wyrdmark-netzones] Lag compensation: every peer records the poses of the objects whose kind has
    /// <see cref="NetKind.HitShapes"/> (host: all, at their authority's capture times; clients: what they see and own).</summary>
    public NetHitHistory? HitHistory
    {
        get; set;
    }

    /// <summary>Host: hand-overs done, forced (the old authority vanished or timed out), in progress.</summary>
    public long Handovers
    {
        get; private set;
    }
    public long ForcedHandovers
    {
        get; private set;
    }
    public int HandoversInProgress => _handing.Count;
    /// <summary>Inputs delivered to this peer's objects, dropped (no authority here), forwarded by the host.</summary>
    public long InputsDelivered
    {
        get; private set;
    }
    public long InputsDropped
    {
        get; private set;
    }
    public long InputsForwarded
    {
        get; private set;
    }
    /// <summary>Host: inputs a client sent back because it was no longer the authority (re-routed, still exactly once).</summary>
    public long InputsBounced
    {
        get; private set;
    }

    private readonly List<int> _handing = new();
    private readonly List<int> _inputSlots = new();             // host: slots with undelivered inputs
    private readonly List<NetTransformState> _smoothing = new();
    private readonly Dictionary<uint, (double T, byte[] G)> _earlyGrants = new();   // client: grants that arrived before their spawn
    private double _lastSmooth = double.NaN;
    private readonly byte[] _blob = new byte[16 * 1024];

    private sealed class PendingInput
    {
        public uint Seq; public NetPlayer From = null!; public byte[] Body = null!; public int Len;
    }
    private readonly Stack<PendingInput> _inputPool = new();

    // ───────────────────────────── host: hand-over ─────────────────────────────

    /// <summary>[wyrdmark-netzones] Host: moves the authority over <paramref name="id"/> to <paramref name="to"/> (null or the
    /// host's own player = the host). No respawn: every client keeps its object; the old authority releases it (state + blob),
    /// the new one is granted it with the inputs the old one never processed. Calling again while one is in progress re-targets it.</summary>
    public void TransferAuthority(NetIdentity id, NetPlayer? to)
    {
        if (!Session.IsHost)
            throw new InvalidOperationException("net: the host moves authorities");
        if (id.Slot < 0 || _slots[id.Slot] is not { Alive: true } h)
            return;
        int target = to == null || to.IsLocal || !to.IsConnected || to.Connection == null ? HostAuthority : to.Id;
        if (h.HandingOver)
        {
            h.HandoverTarget = target;
            return;
        }
        int cur = h.Remote ? h.OwnerId : HostAuthority;
        if (cur == target)
            return;
        h.HandoverTarget = target;
        double now = Session.HostTime;
        if (!h.Remote)
        {
            // the host simulates it: release here, at once
            CaptureStates(h.Id, h.Cur, now);
            h.Pos = h.Id.Owner.Transform.Position;
            h.CurTime = now;
            int n = WriteBlob(h.Id, _blob);
            Grant(h, _blob.AsSpan(0, n), now, forced: false, hostWasAuthority: true);
            return;
        }
        // a client simulates it: ask it to release (the reply carries its last state and blob)
        h.HandingOver = true;
        h.Id.HandingOver = true;
        h.HandoverStart = now;
        _handing.Add(h.Id.Slot);
        if (_clientById.TryGetValue(h.OwnerId, out var oc))
        {
            Span<byte> b = stackalloc byte[16];
            var w = new NetWriter(b);
            w.WriteByte(ARelease);
            w.WriteVarUInt(1);
            w.WriteVarUInt(h.NetId);
            Session.SendRaw(oc.Player, AuthMsg, w.WrittenSpan);
        }
    }

    /// <summary>[wyrdmark-netzones] The peer that simulates the object now: −1 the host, else a player id (host side).</summary>
    public int AuthorityOf(NetIdentity id)
    {
        if (Session.IsHost)
            return id.Slot >= 0 && _slots[id.Slot] is { } h ? (h.Remote ? h.OwnerId : HostAuthority) : HostAuthority;
        return id.HasAuthority ? Session.LocalPlayer!.Id : (id.OwnerPlayerId >= 0 ? id.OwnerPlayerId : HostAuthority);
    }

    internal Vector3 HostPositionOf(NetIdentity id) => id.Slot >= 0 && _slots[id.Slot] is { } h ? h.Pos : id.Owner.Transform.Position;
    internal int HandoverTargetOf(NetIdentity id) => id.Slot >= 0 && _slots[id.Slot] is { HandingOver: true } h ? h.HandoverTarget : int.MinValue;
    /// <summary>Host: the live zone-governed objects (NetZones walks them).</summary>
    internal readonly List<NetIdentity> Governed = new();

    private int WriteBlob(NetIdentity id, byte[] dst)
    {
        if (id.HandoverArr.Length == 0)
            return 0;
        var w = new NetWriter(dst.AsSpan(4));
        foreach (var hs in id.HandoverArr)
        {
            try
            {
                hs.WriteHandover(ref w);
            }
            catch (Exception e) { Warn("handover:" + id.Kind, $"WriteHandover of '{id.Kind}' threw: {e.Message}"); }
        }
        if (w.Overflowed)
        {
            Warn("handover-size:" + id.Kind, $"the hand-over blob of '{id.Kind}' exceeds {dst.Length - 4} bytes");
            return 0;
        }
        int n = w.WrittenSpan.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(dst, n);
        return n + 4;
    }

    private void ReadBlob(NetIdentity id, ReadOnlySpan<byte> blob, double captureTime, bool forced)
    {
        if (id.HandoverArr.Length == 0)
            return;
        bool none = forced || blob.Length < 4;   // no blob at all (the old authority vanished)
        var body = blob.Length >= 4 ? blob[4..] : default;
        var r = new NetReader(body);
        foreach (var hs in id.HandoverArr)
        {
            try
            {
                hs.ReadHandover(ref r, captureTime, none);
            }
            catch (Exception e) { Warn("handover-read:" + id.Kind, $"ReadHandover of '{id.Kind}' threw: {e.Message}"); }
        }
    }

    /// <summary>Host: the authority goes to <c>h.HandoverTarget</c> with the state in <c>h.Cur</c>.</summary>
    private void Grant(HObj h, ReadOnlySpan<byte> blob, double captureTime, bool forced, bool hostWasAuthority)
    {
        var id = h.Id;
        int target = h.HandoverTarget;
        CView? tc = null;
        if (target != HostAuthority && (!_clientById.TryGetValue(target, out tc) || tc.Conn.State != NetConnectionState.Connected))
        {
            target = HostAuthority;
            tc = null;
        }
        int oldOwner = h.Remote ? h.OwnerId : HostAuthority;
        if (h.HandingOver)
        {
            h.HandingOver = false;
            id.HandingOver = false;
            _handing.Remove(id.Slot);
        }
        h.HandoverTarget = int.MinValue;
        Handovers++;
        if (forced)
            ForcedHandovers++;
        var ts = id.TransformStateRef;
        if (target == HostAuthority)
        {
            ts?.MarkVisual();
            h.Remote = false;
            _remoteSlots.Remove(id.Slot);
            h.OwnerId = -1;
            id.OwnerPlayerId = -1;
            id.Authority = NetAuthority.Host;
            SetupStates(id, authorityHere: true);
            ApplyStates(id, h.Cur.AsSpan(0, h.W), captureTime, snap: true);
            if (!hostWasAuthority)
                ReadBlob(id, blob, captureTime, forced);
            RaiseAuthority(id, true);   // the game takes over here (and may catch up to now): part of the smoothed jump
            if (ts != null && ts.ResolveVisual() && !_smoothing.Contains(ts))
                _smoothing.Add(ts);
        }
        else
        {
            var c = tc!;
            if (hostWasAuthority)
            {
                ts?.MarkVisual();
                SetupStates(id, authorityHere: false);
                ApplyStates(id, h.Cur.AsSpan(0, h.W), captureTime, snap: true);   // the host now shows the client's states
                RaiseAuthority(id, false);
                if (ts != null && ts.ResolveVisual() && !_smoothing.Contains(ts))
                    _smoothing.Add(ts);
            }
            if (!h.Remote)
            {
                h.Remote = true;
                _remoteSlots.Add(id.Slot);
            }
            h.OwnerId = target;
            id.OwnerPlayerId = target;
            id.Authority = NetAuthority.Owner;
            h.LastOwned = double.NaN;
            h.OwnedTick = int.MinValue;
            // the grant: state, blob, the inputs the old authority never got
            var w = NetWriter.Rent(64 + h.W * 5 + blob.Length + 64);
            try
            {
                w.WriteByte(AGrant);
                w.WriteVarUInt(h.NetId);
                w.WriteDouble(captureTime);
                w.WriteBool(forced);
                NetDelta.Write(ref w, h.Cur.AsSpan(0, h.W), default, h.Layout);
                w.WriteBytes(blob);
                int pending = PendingCount(h);
                w.WriteVarUInt((ulong)pending);
                if (pending > 0)
                    WritePendingInputs(h, ref w);
                Session.SendRaw(c.Player, AuthMsg, w.WrittenSpan);
            }
            finally { w.Dispose(); }
        }
        // the previous remote authority receives snapshots of it from now on (its baseline is stale)
        if (oldOwner >= 0 && oldOwner != target && _clientById.TryGetValue(oldOwner, out var oc2) && id.Slot < oc2.V.Length && oc2.V[id.Slot].Rel)
            NeedFull(oc2, id.Slot, h.NetId);
        // everyone else that has it: who owns it now
        Span<byte> ob = stackalloc byte[24];
        var ow = new NetWriter(ob);
        ow.WriteByte(AOwner);
        ow.WriteVarUInt(h.NetId);
        ow.WriteVarUInt((ulong)(target + 1));
        var msg = ow.WrittenSpan;
        foreach (var c in _clients)
        {
            if (c.Player.Id == target || id.Slot >= c.V.Length || !c.V[id.Slot].Rel)
                continue;
            Session.SendRaw(c.Player, AuthMsg, msg);
        }
        if (target == HostAuthority)
            FlushInputs(h);
        if (HandedOver != null)
        {
            try
            {
                HandedOver(id, oldOwner, target, forced);
            }
            catch (Exception e) { Warn("handed-over", "HandedOver threw: " + e.Message); }
        }
    }

    private void RaiseAuthority(NetIdentity id, bool gained)
    {
        try
        {
            AuthorityChanged?.Invoke(id, gained);
        }
        catch (Exception e) { Warn("authority-event", "AuthorityChanged threw: " + e.Message); }
    }

    private void OnAuthMsg(NetPlayer from, ref NetReader r)
    {
        byte sub = r.ReadByte();
        if (r.Failed)
            return;
        if (Session.IsHost)
        {
            if (sub == AReleased)
                HostReleased(from, ref r);
            else if (sub == ASubmit)
            {
                uint id = (uint)r.ReadVarUInt();
                var body = r.ReadBytes(4096);
                if (!r.Failed)
                    HostInput(from, id, body);
            }
            else if (sub == ABounce)
            {
                uint id = (uint)r.ReadVarUInt();
                int fromId = (int)r.ReadVarUInt() - 1;
                uint seq = (uint)r.ReadVarUInt();
                var body = r.ReadBytes(4096);
                if (!r.Failed)
                    HostInput(PlayerById(fromId) ?? from, id, body, seq);
            }
            return;
        }
        switch (sub)
        {
            case ARelease:
                ClientRelease(ref r);
                break;
            case AGrant:
                ClientGrant(ref r, null);
                break;
            case AOwner:
                {
                    uint id = (uint)r.ReadVarUInt();
                    int owner = (int)r.ReadVarUInt() - 1;
                    if (r.Failed || !_cobjs.TryGetValue(id, out var o))
                        break;
                    if (o.OwnedHere)
                    {
                        // the host gave it to someone else without our release (we did not answer in time): stop at once
                        if (owner == Session.LocalPlayer?.Id)
                            break;
                        var ts = o.Id.TransformStateRef;
                        ts?.MarkVisual();
                        o.OwnedHere = false;
                        _ownedCount--;
                        SetupStates(o.Id, authorityHere: false);
                        var words = _scratch.AsSpan(0, o.W);
                        CaptureStates(o.Id, words, Session.HostTime);
                        ApplyStates(o.Id, words, Session.HostTime, snap: true);
                        o.Id.OwnerPlayerId = owner;
                        o.Id.Authority = owner >= 0 ? NetAuthority.Owner : NetAuthority.Host;
                        RaiseAuthority(o.Id, false);
                        if (ts != null && ts.ResolveVisual() && !_smoothing.Contains(ts))
                            _smoothing.Add(ts);
                        break;
                    }
                    o.Id.OwnerPlayerId = owner;
                    o.Id.Authority = owner >= 0 ? NetAuthority.Owner : NetAuthority.Host;
                    break;
                }
            case AInput:
                {
                    uint id = (uint)r.ReadVarUInt();
                    int fromId = (int)r.ReadVarUInt() - 1;
                    uint seq = (uint)r.ReadVarUInt();
                    var body = r.ReadBytes(4096);
                    if (r.Failed)
                        break;
                    if (_cobjs.TryGetValue(id, out var o) && o.OwnedHere)
                    {
                        DeliverInput(o.Id, PlayerById(fromId), body);
                        break;
                    }
                    // not ours (any more: released on our own, the host did not know yet): back to the host, which re-routes it
                    var w = NetWriter.Rent(body.Length + 24);
                    try
                    {
                        w.WriteByte(ABounce);
                        w.WriteVarUInt(id);
                        w.WriteVarUInt((ulong)(fromId + 1));
                        w.WriteVarUInt(seq);
                        w.WriteBytes(body);
                        Session.SendRawToHost(AuthMsg, w.WrittenSpan);
                    }
                    finally { w.Dispose(); }
                    break;
                }
        }
    }

    private void HostReleased(NetPlayer from, ref NetReader r)
    {
        int n = r.ReadVarCount(4096);
        for (int i = 0; i < n && !r.Failed; i++)
        {
            uint netId = (uint)r.ReadVarUInt();
            bool has = r.ReadBool();
            if (!_slotByNetId.TryGetValue(netId, out int s))
            {
                if (has)
                    return;
                continue;
            }   // despawned meanwhile (the rest cannot be parsed)
            var h = _slots[s]!;
            double t = Session.HostTime;
            if (has)
            {
                t = r.ReadDouble();
                var words = _scratch.AsSpan(0, h.W);
                NetDelta.Read(ref r, words, default, h.Layout);
                var blob = r.ReadBytes(16 * 1024);
                if (r.Failed)
                    return;
                if (h.OwnerId != from.Id || !h.Remote)
                    continue;   // stale (already forced, or another hand-over)
                if (!h.HandingOver)
                {
                    h.HandingOver = true;
                    h.Id.HandingOver = true;
                    h.HandoverTarget = HostAuthority;
                    _handing.Add(s);
                }   // a voluntary release (the client leaves)
                words.CopyTo(h.Cur);
                h.CurTime = Math.Clamp(t, Session.HostTime - 1.0, Session.HostTime);
                var ts = h.Id.TransformStateRef;
                if (ts != null)
                    h.Pos = ts.DecodePosition(words.Slice(h.Id.OffsetOf(ts), ts.Layout.Count));
                t = Math.Clamp(t, Session.HostTime - 1.0, Session.HostTime + 0.25);
                Grant(h, blob, t, forced: false, hostWasAuthority: false);
            }
            else if (h.HandingOver && h.OwnerId == from.Id)
                Grant(h, default, double.IsNaN(h.LastOwned) ? t : h.LastOwned, forced: true, hostWasAuthority: false);
        }
    }

    /// <summary>Host, every tick: hand-overs whose old authority went silent are forced.</summary>
    private void HostHandoverTimers(double now)
    {
        for (int i = _handing.Count - 1; i >= 0; i--)
        {
            if (i >= _handing.Count)
                continue;
            var h = _slots[_handing[i]];
            if (h == null || !h.Alive)
            {
                _handing.RemoveAt(i);
                continue;
            }
            bool gone = !_clientById.TryGetValue(h.OwnerId, out var oc) || oc.Conn.State != NetConnectionState.Connected;
            if (gone || now - h.HandoverStart > HandoverTimeout)
                Grant(h, default, double.IsNaN(h.LastOwned) ? now : h.LastOwned, forced: true, hostWasAuthority: false);
        }
    }

    // ───────────────────────────── client: release / grant ─────────────────────────────

    private void ClientRelease(ref NetReader r)
    {
        int n = r.ReadVarCount(4096);
        if (r.Failed || n == 0)
            return;
        var w = NetWriter.Rent(64 + n * 96);
        try
        {
            w.WriteByte(AReleased);
            w.WriteVarUInt((ulong)n);
            double now = Session.HostTime;
            for (int i = 0; i < n && !r.Failed; i++)
            {
                uint id = (uint)r.ReadVarUInt();
                w.WriteVarUInt(id);
                if (!_cobjs.TryGetValue(id, out var o) || !o.OwnedHere)
                {
                    w.WriteBool(false);
                    continue;
                }
                var words = _scratch.AsSpan(0, o.W);
                CaptureStates(o.Id, words, now);
                int bn = WriteBlob(o.Id, _blob);
                w.WriteBool(true);
                w.WriteDouble(now);
                NetDelta.Write(ref w, words, default, o.Layout);
                w.WriteBytes(_blob.AsSpan(0, bn));
                // no longer ours: shown from the host's states from here on, held where it is until they come
                var ts = o.Id.TransformStateRef;
                ts?.MarkVisual();
                o.OwnedHere = false;
                _ownedCount--;
                o.Id.OwnerPlayerId = -1;
                o.Id.Authority = NetAuthority.Owner;
                SetupStates(o.Id, authorityHere: false);
                ApplyStates(o.Id, words, now, snap: true);
                RaiseAuthority(o.Id, false);
                if (ts != null && ts.ResolveVisual() && !_smoothing.Contains(ts))
                    _smoothing.Add(ts);
            }
            Session.SendRawToHost(AuthMsg, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    private void ClientGrant(ref NetReader r, CObj? spawned)
    {
        uint id = (uint)r.ReadVarUInt();
        if (r.Failed)
            return;
        if (spawned == null && !_cobjs.ContainsKey(id))
        {
            // before its spawn (same channel, the spawn follows at the host's next tick): keep the grant for it
            _earlyGrants[id] = (Session.HostTime, r.ReadToEnd().ToArray());
            if (_earlyGrants.Count > 64)
                PruneEarlyGrants();
            return;
        }
        var o = spawned ?? _cobjs[id];
        double t = r.ReadDouble();
        bool forced = r.ReadBool();
        var words = _scratch.AsSpan(0, o.W);
        NetDelta.Read(ref r, words, default, o.Layout);
        var blob = r.ReadBytes(16 * 1024);
        int pending = r.ReadVarCount(4096);
        if (r.Failed)
            return;
        var ts = o.Id.TransformStateRef;
        ts?.MarkVisual();
        if (!o.OwnedHere)
        {
            o.OwnedHere = true;
            _ownedCount++;
        }
        o.Predicted = false;
        o.Id.OwnerPlayerId = Session.LocalPlayer!.Id;
        o.Id.Authority = NetAuthority.Owner;
        SetupStates(o.Id, authorityHere: true);
        ApplyStates(o.Id, words, t, snap: true);
        o.LastSent ??= new uint[Math.Max(1, o.W)];
        words.CopyTo(o.LastSent);
        o.LastSentTime = Session.HostTime;
        ReadBlob(o.Id, blob, t, forced);
        RaiseAuthority(o.Id, true);   // the game takes over here (and may catch up to now): part of the smoothed jump
        if (ts != null && ts.ResolveVisual() && !_smoothing.Contains(ts))
            _smoothing.Add(ts);
        for (int i = 0; i < pending && !r.Failed; i++)
        {
            int fromId = (int)r.ReadVarUInt() - 1;
            r.ReadVarUInt();
            var body = r.ReadBytes(4096);
            if (!r.Failed)
                DeliverInput(o.Id, PlayerById(fromId), body);
        }
    }

    /// <summary>Client: grants whose spawn never came (the object moved on before it was relevant here) are dropped after 5 s.</summary>
    private void PruneEarlyGrants()
    {
        double now = Session.HostTime;
        List<uint>? drop = null;
        foreach (var (k, v) in _earlyGrants)
        if (now - v.T > 5)
            (drop ??= new()).Add(k);
        if (drop != null)
        foreach (var k in drop)
            _earlyGrants.Remove(k);
    }

    /// <summary>Client spawn: a grant that came first is applied now.</summary>
    private void ApplyEarlyGrant(CObj o)
    {
        if (_earlyGrants.Count == 0 || !_earlyGrants.Remove(o.NetId, out var eg))
            return;
        var g = eg.G;
        Span<byte> head = stackalloc byte[8];
        var hw = new NetWriter(head);
        hw.WriteVarUInt(o.NetId);
        var all = new byte[hw.WrittenSpan.Length + g.Length];
        hw.WrittenSpan.CopyTo(all);
        g.CopyTo(all, hw.WrittenSpan.Length);
        var r = new NetReader(all);
        ClientGrant(ref r, o);
    }

    // ───────────────────────────── inputs ─────────────────────────────

    /// <summary>[wyrdmark-netzones] Sends <paramref name="body"/> to whichever peer simulates <paramref name="target"/> (a hit, a
    /// command). Reliable, ordered per object, delivered exactly once across hand-overs: the host keeps what the old authority
    /// never got and hands it to the new one with the grant. On the authority itself it is delivered at once.</summary>
    public void SendInput(NetIdentity target, ReadOnlySpan<byte> body)
    {
        if (!Session.IsConnected || target.NetId == 0)
            return;
        if (Session.IsHost)
        {
            HostInput(Session.LocalPlayer!, target.NetId, body);
            return;
        }
        if (_cobjs.TryGetValue(target.NetId, out var o) && o.OwnedHere)
        {
            DeliverInput(o.Id, Session.LocalPlayer!, body);
            return;
        }
        var w = NetWriter.Rent(body.Length + 16);
        try
        {
            w.WriteByte(ASubmit);
            w.WriteVarUInt(target.NetId);
            w.WriteBytes(body);
            Session.SendRawToHost(AuthMsg, w.WrittenSpan);
        }
        finally { w.Dispose(); }
    }

    private void HostInput(NetPlayer from, uint netId, ReadOnlySpan<byte> body, uint bouncedSeq = 0)
    {
        if (!_slotByNetId.TryGetValue(netId, out int s) || _slots[s] is not { Alive: true } h)
        {
            InputsDropped++;
            return;
        }
        h.Inputs ??= new List<PendingInput>(4);
        if (h.Inputs.Count >= 256)
        {
            var old = h.Inputs[0];
            h.Inputs.RemoveAt(0);
            Recycle(old);
            InputsDropped++;
        }
        var p = _inputPool.Count > 0 ? _inputPool.Pop() : new PendingInput();
        p.Seq = bouncedSeq != 0 ? bouncedSeq : ++h.InputSeq;
        p.From = from;
        p.Body = ArrayPool<byte>.Shared.Rent(Math.Max(1, body.Length));
        p.Len = body.Length;
        body.CopyTo(p.Body);
        if (bouncedSeq != 0)
        {
            // keep the per-object order: a bounced input goes before the ones queued after it
            int at = h.Inputs.Count;
            while (at > 0 && h.Inputs[at - 1].Seq > bouncedSeq)
                at--;
            h.Inputs.Insert(at, p);
            InputsBounced++;
        }
        else
            h.Inputs.Add(p);
        if (!h.InputListed)
        {
            h.InputListed = true;
            _inputSlots.Add(s);
        }
        FlushInputs(h);
    }

    private void Recycle(PendingInput p)
    {
        ArrayPool<byte>.Shared.Return(p.Body);
        p.Body = null!;
        p.From = null!;
        _inputPool.Push(p);
    }

    private static int PendingCount(HObj h) => h.Inputs?.Count ?? 0;

    private void WritePendingInputs(HObj h, ref NetWriter w)
    {
        var list = h.Inputs!;
        foreach (var p in list)
        {
            w.WriteVarUInt((ulong)(p.From.Id + 1));
            w.WriteVarUInt(p.Seq);
            w.WriteBytes(p.Body.AsSpan(0, p.Len));
            InputsForwarded++;
        }
        foreach (var p in list)
            Recycle(p);
        list.Clear();
    }

    /// <summary>Host: hands queued inputs to the object's authority, unless a hand-over holds them.</summary>
    private void FlushInputs(HObj h)
    {
        var list = h.Inputs;
        if (list == null || list.Count == 0 || h.HandingOver || !h.Alive)
            return;
        if (!h.Remote)
        {
            // drain into locals first: a handler may send more inputs (they queue behind)
            int n = list.Count;
            for (int i = 0; i < n && i < list.Count; i++)
                DeliverInput(h.Id, list[i].From, list[i].Body.AsSpan(0, list[i].Len));
            for (int i = 0; i < n && list.Count > 0; i++)
            {
                Recycle(list[0]);
                list.RemoveAt(0);
            }
            return;
        }
        if (!_clientById.TryGetValue(h.OwnerId, out var c) || h.Id.Slot >= c.V.Length || !c.V[h.Id.Slot].Rel)
            return;   // its spawn is not out yet
        foreach (var p in list)
        {
            var w = NetWriter.Rent(p.Len + 24);
            try
            {
                w.WriteByte(AInput);
                w.WriteVarUInt(h.NetId);
                w.WriteVarUInt((ulong)(p.From.Id + 1));
                w.WriteVarUInt(p.Seq);
                w.WriteBytes(p.Body.AsSpan(0, p.Len));
                Session.SendRaw(c.Player, AuthMsg, w.WrittenSpan);
            }
            finally { w.Dispose(); }
            InputsForwarded++;
            Recycle(p);
        }
        list.Clear();
    }

    private void HostFlushPendingInputs()
    {
        for (int i = _inputSlots.Count - 1; i >= 0; i--)
        {
            var h = _slots[_inputSlots[i]];
            if (h == null || !h.Alive || h.Inputs == null || h.Inputs.Count == 0)
            {
                if (h != null)
                {
                    h.InputListed = false;
                    if (!h.Alive && h.Inputs != null)
                    {
                        foreach (var p in h.Inputs)
                            Recycle(p);
                        h.Inputs.Clear();
                    }
                }
                _inputSlots.RemoveAt(i);
                continue;
            }
            FlushInputs(h);
        }
    }

    private void DeliverInput(NetIdentity id, NetPlayer? from, ReadOnlySpan<byte> body)
    {
        InputsDelivered++;
        if (InputReceived == null)
            return;
        try
        {
            InputReceived(id, from ?? Session.HostPlayer!, body);
        }
        catch (Exception e) { Warn("input-handler", "InputReceived threw: " + e.Message); }
    }

    private NetPlayer? PlayerById(int id)
    {
        var players = Session.Players;
        for (int i = 0; i < players.Count; i++)
        if (players[i].Id == id)
            return players[i];
        return null;
    }

    /// <summary>[wyrdmark-netzones] Client: gives every zone-governed object it simulates back to the host now (state + blob), before
    /// it leaves (unsubscribe its zones first, flush, then disconnect once <see cref="NetConnection.ReliablePendingBytes"/> is 0): the
    /// next owner continues them exactly instead of a forced hand-over from the last received state. Returns how many.</summary>
    public int ReleaseAuthorities()
    {
        if (!Session.IsClient || !Session.IsConnected)
            return 0;
        int n = 0;
        foreach (var o in _cList)
        if (o.OwnedHere && o.Id.ZoneGoverned)
            n++;
        if (n == 0)
            return 0;
        var w = NetWriter.Rent(16 + n * 8);
        try
        {
            w.WriteByte(ARelease);
            w.WriteVarUInt((ulong)n);
            foreach (var o in _cList)
            if (o.OwnedHere && o.Id.ZoneGoverned)
                w.WriteVarUInt(o.NetId);
            var r = new NetReader(w.WrittenSpan);
            r.ReadByte();
            ClientRelease(ref r);   // the same path as a host's request (captures, flips, replies)
        }
        finally { w.Dispose(); }
        return n;
    }

    // ───────────────────────────── smoothing, lag-compensation records ─────────────────────────────

    private void TickSmoothing(double now)
    {
        double dt = double.IsNaN(_lastSmooth) ? 0 : Math.Clamp(now - _lastSmooth, 0, 0.25);
        _lastSmooth = now;
        for (int i = _smoothing.Count - 1; i >= 0; i--)
            if (!_smoothing[i].Smooth(dt))
                _smoothing.RemoveAt(i);
    }

    /// <summary>[wyrdmark-netzones] Each remote object gets its own interpolation delay beyond <see cref="InterpolationDelay"/>,
    /// scaled to the rate its states arrive at (<see cref="NetTransformState.ExtraDelay"/>, up to <see cref="MaxAdaptiveDelay"/>):
    /// far objects sent at a few Hz interpolate instead of extrapolating and snapping. Off by default (objects keep the shared
    /// delay); WYRDMARK turns it on with the rate LOD. Set before objects spawn.</summary>
    public bool AdaptiveInterpolation
    {
        get; set;
    }
    public double MaxAdaptiveDelay { get; set; } = 0.6;

    // ── [wyrdmark-netzones] the client's render clock ──
    private double _renderClock = double.NaN, _renderLocal;
    /// <summary>Client: how fast the render clock may run faster or slower than real time to absorb a correction of the
    /// host-clock estimate (0.2 = 20 %); corrections beyond <see cref="RenderClockSnap"/> seconds jump.</summary>
    public double RenderClockSlew { get; set; } = 0.2;
    public double RenderClockSnap { get; set; } = 1.0;
    /// <summary>The time remote objects are drawn at: host time − <see cref="InterpolationDelay"/>, slewed — when the session
    /// corrects its estimate of the host clock (it snaps on a jump over 250 ms), the drawn world speeds up or slows down for a
    /// moment instead of jumping. Attacks send this as their render time (lag compensation).</summary>
    public double RenderTime => Session.IsHost ? Session.HostTime - InterpolationDelay : (double.IsNaN(_renderClock) ? Session.HostTime - InterpolationDelay : _renderClock);

    private double AdvanceRenderClock(double hostNow)
    {
        double target = hostNow - InterpolationDelay, local = Session.LocalTime;
        if (double.IsNaN(_renderClock))
        {
            _renderClock = target;
            _renderLocal = local;
            return target;
        }
        double dt = Math.Max(0, local - _renderLocal);
        _renderLocal = local;
        _renderClock += dt;
        double err = target - _renderClock;
        if (Math.Abs(err) > RenderClockSnap)
            _renderClock = target;
        else
            _renderClock += Math.Clamp(err, -RenderClockSlew * dt, RenderClockSlew * dt);
        return _renderClock;
    }

    /// <summary>Transform states whose visual offset is decaying (tests, the dev tab).</summary>
    public int SmoothingCount => _smoothing.Count;
    internal void AddSmoothing(NetTransformState ts)
    {
        if (!_smoothing.Contains(ts))
            _smoothing.Add(ts);
    }

    private void RecordHit(NetIdentity id, ReadOnlySpan<uint> words, double time)
    {
        var hh = HitHistory;
        var ts = id.TransformStateRef;
        if (hh == null || ts == null || !hh.IsTracked(id.NetId))
            return;
        ts.Decode(words.Slice(id.OffsetOf(ts), ts.Layout.Count), out var p, out var q, out _);
        hh.Record(id.NetId, time, p, q);
    }

    private void TrackHit(NetIdentity id, NetKind? kind)
    {
        if (HitHistory == null || kind?.HitShapes is not { Length: > 0 } shapes || id.TransformStateRef == null)
            return;
        HitHistory.Track(id.NetId, shapes);
    }
}
