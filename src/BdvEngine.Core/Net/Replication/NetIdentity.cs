// [net] NetIdentity: the component that makes a SimObject replicated (net id, owner, kind), and the kind registry types.
namespace BdvEngine.Net;

/// <summary>Who writes an object's state.</summary>
public enum NetAuthority : byte
{
    /// <summary>The host captures it and replicates it to the clients that see it.</summary>
    Host,
    /// <summary>The owning client captures it and sends it to the host (client-authoritative movement for co-op); the host
    /// validates (<see cref="NetReplication.ValidateOwned"/>) and replicates it to the others.</summary>
    Owner,
}

/// <summary>What a kind's factory gets on a client when the host spawns an object of that kind there.</summary>
public readonly struct NetSpawnInfo
{
    public uint NetId
    {
        get; init;
    }
    public string Kind
    {
        get; init;
    }
    /// <summary>The owning player's id, or −1 (the world).</summary>
    public int OwnerPlayerId
    {
        get; init;
    }
    public bool IsLocallyOwned
    {
        get; init;
    }
    public NetAuthority Authority
    {
        get; init;
    }
}

/// <summary>[wyrdmark-netzones] Simulation state that is not replicated every tick but must move with the authority when an
/// object is handed over (AI target, timers, the current attack, a random stream): the old owner writes it, the new owner reads
/// it before it simulates the object. Implemented by components or behaviours, collected like <see cref="INetState"/>.</summary>
public interface INetHandoverState
{
    /// <summary>The old authority, at the hand-over: everything the next authority needs to continue exactly.</summary>
    void WriteHandover(ref NetWriter w);
    /// <summary>The new authority, before it simulates the object. <paramref name="captureTime"/> is the host time the state was
    /// taken at (the object can catch up to now); <paramref name="forced"/>: the old owner vanished, the blob is empty.</summary>
    void ReadHandover(ref NetReader r, double captureTime, bool forced);
}

/// <summary>Builds the client-side object of a kind: the same replicated components (<see cref="INetState"/>) in the same
/// order as the host's objects of that kind.</summary>
public delegate SimObject NetFactory(in NetSpawnInfo info);

/// <summary>A registered kind: its factory, an optional despawn action, and relevancy defaults.</summary>
public sealed class NetKind
{
    public string Key
    {
        get;
    }
    public NetFactory Factory
    {
        get;
    }
    /// <summary>Client: removes the object (default: detach it from its parent and unload it).</summary>
    public Action<SimObject>? Despawn
    {
        get; init;
    }
    /// <summary>Objects of this kind are relevant to a client within this distance (m) of the client's focus; ≤ 0 =
    /// <see cref="NetReplication.DefaultRadius"/>.</summary>
    public float Radius
    {
        get; init;
    }
    /// <summary>Priority weight (how fast its accumulator grows).</summary>
    public float Priority { get; init; } = 1f;
    /// <summary>Relevant to every client wherever it is (clock, weather, the church).</summary>
    public bool AlwaysRelevant
    {
        get; init;
    }
    /// <summary>[wyrdmark-netzones] Objects of this kind are simulated by the owner of the zone they stand in
    /// (<see cref="NetZones"/>: host or the nearest client), handed over without a respawn when that changes.</summary>
    public bool ZoneGoverned
    {
        get; init;
    }
    /// <summary>[wyrdmark-netzones] Hit volumes in the object's local space: every peer's <see cref="NetReplication.HitHistory"/>
    /// tracks objects of this kind for lag-compensated hit tests (rewind).</summary>
    public NetHitShape[]? HitShapes
    {
        get; init;
    }
    internal NetKind(string key, NetFactory factory)
    {
        Key = key;
        Factory = factory;
    }
    public override string ToString() => Key;
}

/// <summary>
/// [net] Makes a <see cref="SimObject"/> replicated. The host spawns it (<see cref="NetReplication.Spawn"/>) with a kind key
/// and an optional owner; clients get it built by the kind's factory. Its replicated state is every <see cref="INetState"/>
/// among the object's components and behaviours, in order (taken when it spawns).
/// </summary>
public sealed class NetIdentity : IComponent
{
    private SimObject _owner = null!;
    internal INetState[] StatesArr = Array.Empty<INetState>();
    internal INetHandoverState[] HandoverArr = Array.Empty<INetHandoverState>();   // [wyrdmark-netzones]
    internal int[] Offsets = Array.Empty<int>();
    internal NetLayout LayoutAll = NetLayout.Empty;
    internal NetTransformState? TransformStateRef;
    internal int Slot = -1;
    internal bool Unloading;

    public string Name => "NetIdentity";
    public SimObject Owner => _owner;

    /// <summary>Assigned by the host when spawned (0 = not replicated).</summary>
    public uint NetId
    {
        get; internal set;
    }
    public string Kind { get; internal set; } = "";
    /// <summary>The owning player's id (<see cref="NetPlayer.Id"/>), or −1 for the world (the host).</summary>
    public int OwnerPlayerId { get; internal set; } = -1;
    public NetAuthority Authority { get; set; } = NetAuthority.Host;
    /// <summary>Host authority with an owner: the owner predicts it from its inputs and reconciles on the host's states
    /// (<see cref="NetReplication.Reconcile"/>) instead of interpolating them.</summary>
    public bool Predicted
    {
        get; set;
    }
    /// <summary>Overrides the kind's relevancy radius (≤ 0: the kind's).</summary>
    public float RelevancyRadius
    {
        get; set;
    }
    /// <summary>Relevant to every client (overrides the kind).</summary>
    public bool AlwaysRelevant
    {
        get; set;
    }
    /// <summary>Priority weight multiplier.</summary>
    public float Priority { get; set; } = 1f;
    /// <summary>The replication that spawned or received it (null before / after).</summary>
    public NetReplication? Replication
    {
        get; internal set;
    }
    /// <summary>[wyrdmark-netzones] Simulated by the owner of its zone (<see cref="NetZones"/>; set by the kind or before
    /// <see cref="NetReplication.Spawn"/>). The authority moves between peers with <see cref="NetReplication.TransferAuthority"/>.</summary>
    public bool ZoneGoverned
    {
        get; set;
    }
    /// <summary>[wyrdmark-netzones] The zone (packed x, z) the zone layer last placed it in (host).</summary>
    public long Zone { get; internal set; } = long.MinValue;
    /// <summary>[wyrdmark-netzones] An authority hand-over of this object is in progress (host: released and not yet granted).</summary>
    public bool HandingOver
    {
        get; internal set;
    }

    public IReadOnlyList<INetState> States => StatesArr;
    public NetLayout Layout => LayoutAll;
    /// <summary>The object's <see cref="NetTransformState"/>, if it has one.</summary>
    public NetTransformState? TransformState => TransformStateRef;
    public bool IsSpawned => NetId != 0 && Replication != null;
    /// <summary>Owned by the local player.</summary>
    public bool IsLocallyOwned => Replication != null && OwnerPlayerId >= 0 && Replication.Session.LocalPlayer?.Id == OwnerPlayerId;
    /// <summary>This peer writes the state: the host for host-authority objects, the owning client for owner-authority ones.</summary>
    public bool HasAuthority => Replication != null && (Authority == NetAuthority.Owner && OwnerPlayerId >= 0
        ? IsLocallyOwned
        : Replication.Session.IsHost);

    /// <summary>The offset of a state's words in <see cref="Layout"/>.</summary>
    public int OffsetOf(INetState state)
    {
        for (int i = 0; i < StatesArr.Length; i++)
        if (ReferenceEquals(StatesArr[i], state))
            return Offsets[i];
        return -1;
    }

    public T? GetState<T>() where T : class, INetState
    {
        foreach (var s in StatesArr)
        if (s is T t)
            return t;
        return null;
    }

    /// <summary>Collects the object's states (components, then behaviours) and the combined layout.</summary>
    internal void CollectStates()
    {
        var list = new List<INetState>();
        foreach (var c in _owner.Components)
        if (c is INetState s)
            list.Add(s);
        foreach (var b in _owner.Behaviors)
        if (b is INetState s && !list.Contains(s))
            list.Add(s);
        StatesArr = list.ToArray();
        Offsets = new int[StatesArr.Length];
        var layouts = new List<NetLayout>();
        int o = 0;
        for (int i = 0; i < StatesArr.Length; i++)
        {
            Offsets[i] = o;
            o += StatesArr[i].Layout.Count;
            layouts.Add(StatesArr[i].Layout);
        }
        LayoutAll = NetLayout.Concat(layouts);
        TransformStateRef = null;
        foreach (var s in StatesArr)
        if (s is NetTransformState t)
        {
            TransformStateRef = t;
            break;
        }
        // [wyrdmark-netzones] what moves with the authority at a hand-over
        var ho = new List<INetHandoverState>();
        foreach (var c in _owner.Components)
        if (c is INetHandoverState h)
            ho.Add(h);
        foreach (var b in _owner.Behaviors)
        if (b is INetHandoverState h && !ho.Contains(h))
            ho.Add(h);
        HandoverArr = ho.ToArray();
    }

    public void SetOwner(SimObject owner) => _owner = owner;
    public void Load()
    {
    }
    /// <summary>An object unloaded on the host despawns everywhere.</summary>
    public void Unload()
    {
        if (Unloading)
            return;
        Unloading = true;
        try
        {
            Replication?.OnIdentityUnloaded(this);
        }
        finally { Unloading = false; }
    }
    public void Update(double deltaTime)
    {
    }
    public override string ToString() => $"NetIdentity #{NetId} {Kind} owner {OwnerPlayerId}";
}
