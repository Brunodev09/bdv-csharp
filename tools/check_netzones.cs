#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine.Core/BdvEngine.Core.csproj
// [wyrdmark-netzones] Open-world multiplayer gate (docs/native/netzones.md): zone authority + hand-over, record deltas + zone
// resyncs, interest from WorldStreamer, bandwidth budgets, SecureTransport, clock sync + lag compensation.
//
//   dotnet run -c Release tools/check_netzones.cs                    (CPU only; ~3–6 min with the 30-minute simulated soak)
//   dotnet run -c Release tools/check_netzones.cs -- --soak-minutes 5 (a shorter soak)    --clients 10 --creatures 600
//   … -- --stress 8     8 CPU-burning threads (the machine under load: bursty UDP delivery, slow frames)
//   Debug and Release both measure the soak honestly: it runs after the main phase RETURNED, every departed peer is watched by
//   weak references, and one still reachable is traced from the static fields (or reported as held by a stack / GC handle).
//
// A DEDICATED server (NetSession.StartServer) and 10 headless clients, all in this process on SIMULATED time (30 frames per
// simulated second), over real UDP sockets on 127.0.0.1, every client behind SecureTransport over NetSim (loss, latency,
// jitter, duplication, reordering both ways). Each client: an avatar walking a route, a WorldStreamer whose zone layer is its
// net interest, a TerrainData mirrored from the records. 600 zone-governed creatures wander (deterministic AI whose state moves
// with the authority); clients hit them (entity inputs), build, dig, fell trees, move chest items, race for drops; one client
// leaves gracefully, one crashes, new ones join; one walks away and comes back (delta resync).
//
// Checks: hand-overs (never two simulators, no lost or respawned creature, AI state + inputs transferred exactly, no visual
// pop), records (byte-equal on every synced peer, terrain mirrors equal E2's own bytes, conserved chest items, one winner per
// drop, rejections rolled back), resyncs (full + delta), persistence (ChunkStore bytes = section bytes), interest = the
// streamer's zones, bandwidth per client (budget, vs the TS server), clock sync, lag compensation (rewind vs none), security
// (pinning, cookie, replay, tamper, no plaintext), the soak (memory and counters bounded).
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime;
using System.Text;
using BdvEngine;
using BdvEngine.Net;
using BdvEngine.Streaming;
using GateKit;

int soakMinutes = 30, nClients = 10, nCreatures = 600;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--soak-minutes") soakMinutes = int.Parse(args[i + 1]);
    if (args[i] == "--clients") nClients = int.Parse(args[i + 1]);
    if (args[i] == "--creatures") nCreatures = int.Parse(args[i + 1]);
    if (args[i] == "--stress") Stress.Threads = int.Parse(args[i + 1]);
}
Stress.Start();
Console.WriteLine($"Netzones gate — {Environment.ProcessorCount} processors, {Jobs.Workers} job workers; {nClients} clients, {nCreatures} creatures, soak {soakMinutes} min simulated");

void Section(string name, Action body)
{
    try { body(); }
    catch (Exception e) { Gate.Check(name + " (threw)", false, e.ToString()); }
}

var swAll = Stopwatch.StartNew();
World? world = null;
// (the soak runs after Run has RETURNED: a frame still on the stack keeps its locals — in a Debug build or tier-0 code every
// `foreach (var p in …)` variable to the end of the method — so peers that leave during the soak must not be visible to one)
Section("main", () => { world = new World(nClients, nCreatures); world.Run(); });
Section("soak", () => world?.SoakPhase(soakMinutes));
Section("security", Security.Run);
Section("lag compensation", LagComp.Run);
Section("clock sync", ClockSync.Run);
Stress.Stop();
Gate.Info($"total {swAll.Elapsed.TotalSeconds:F0} s real");
return Gate.Report("NETZONES PASS", "NETZONES FAIL");

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  the world rig
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

static class K
{
    public const double Dt = 1.0 / 30;
    public const float Half = 480f;              // the playable square: ±480 m (15 × 15 zones of 64 m)
    public const float CreatureSpeedMax = 3f;
    public const uint MaxHp = 1000;
    public static NetMessageRegistry Registry()
    {
        var r = new NetMessageRegistry();
        NetReplication.RegisterMessages(r); NetZones.RegisterMessages(r); NetRecords.RegisterMessages(r);
        return r;
    }
    public static NetConfig Config() => new() { GameId = "netzones-gate", GameVersion = "1", MaxPlayers = 32, TickRate = 30, TimeoutSeconds = 6, HandshakeTimeoutSeconds = 12, AckDelay = 0.05 };
    public static ulong Mix(ulong x) { x += 0x9E3779B97F4A7C15UL; x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL; x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL; return x ^ (x >> 31); }
}

/// <summary>A creature: replicated index, hp and damage total; its AI state (random stream, target, sim clock) moves with the
/// authority through the hand-over blob, so the new owner continues the exact path.</summary>
sealed class Beast : NetStateComponent, INetHandoverState
{
    public readonly NetUInt Idx = new(12);
    public readonly NetUInt Hp = new(10);
    public readonly NetUInt Damage = new(32);
    public ulong Rng; public Vector3 Pos, Target; public double SimTime; public float Speed;
    public int ForcedHandovers, Blobs; public bool Restart;
    public Beast() => Fields(Idx, Hp, Damage);
    public override string Name => "Beast";

    public static Beast Init(Beast b, int idx, double t0)
    {
        b.Idx.Value = (uint)idx; b.Hp.Value = K.MaxHp; b.Damage.Value = 0;
        b.Rng = K.Mix((ulong)idx * 7919 + 17);
        float x = (float)((K.Mix(b.Rng ^ 1) % 9000) / 9000.0 * 2 - 1) * K.Half, z = (float)((K.Mix(b.Rng ^ 2) % 9000) / 9000.0 * 2 - 1) * K.Half;
        b.Pos = new Vector3(x, 0, z); b.Target = b.Pos; b.SimTime = t0;
        b.Speed = 1f + (float)(K.Mix(b.Rng ^ 3) % 1000) / 1000f * (K.CreatureSpeedMax - 1f);
        return b;
    }

    /// <summary>One AI step (identical on every peer: plain float math on the transferred state).</summary>
    public static void Step(ref ulong rng, ref Vector3 pos, ref Vector3 target, float speed, float dt)
    {
        var d = target - pos; float len = d.Length();
        if (len < 0.5f)
        {
            rng = K.Mix(rng);
            float ox = (float)((rng & 0xFFFF) / 65535.0 * 2 - 1) * 40f, oz = (float)(((rng >> 16) & 0xFFFF) / 65535.0 * 2 - 1) * 40f;
            target = new Vector3(Math.Clamp(pos.X + ox, -K.Half, K.Half), 0, Math.Clamp(pos.Z + oz, -K.Half, K.Half));
            return;
        }
        pos += d / len * MathF.Min(len, speed * dt);
    }

    public void Advance(double until)
    {
        while (SimTime + K.Dt <= until + 1e-9) { SimTime += K.Dt; Step(ref Rng, ref Pos, ref Target, Speed, (float)K.Dt); }
        var t = Owner.Transform;
        var dir = Target - Pos;
        t.Position = Pos;
        if (dir.LengthSquared() > 1e-4f) { t.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(dir.X, dir.Z)); t.UseOrientation = true; }
    }

    public void WriteHandover(ref NetWriter w)
    {
        w.WriteUInt64(Rng); w.WriteFloat(Pos.X); w.WriteFloat(Pos.Y); w.WriteFloat(Pos.Z);
        w.WriteFloat(Target.X); w.WriteFloat(Target.Y); w.WriteFloat(Target.Z); w.WriteDouble(SimTime); w.WriteFloat(Speed);
    }

    public void ReadHandover(ref NetReader r, double captureTime, bool forced)
    {
        if (forced)
        {
            // the old authority vanished: continue from the last replicated pose with a fresh deterministic stream
            ForcedHandovers++;
            Rng = K.Mix(Rng ^ (ulong)Idx.Value ^ 0xF0F0);
            Pos = Owner.Transform.Position; Target = Pos;
            Restart = true;   // it stood still while nobody simulated it: go on from now (the takeover handler)
            return;
        }
        Rng = r.ReadUInt64(); Pos = new Vector3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat());
        Target = new Vector3(r.ReadFloat(), r.ReadFloat(), r.ReadFloat()); SimTime = r.ReadDouble(); Speed = r.ReadFloat();
        Blobs++;
    }
}

static class Factory
{
    static int _id = 1;
    public static SimObject Creature()
    {
        var o = new SimObject(_id++, "beast");
        o.AddComponent(new NetTransformState(1024, 18, NetTransformState.RotationMode.Yaw, velocity: false));   // as TS: position + yaw
        o.AddComponent(new Beast());
        return o;
    }
    public static SimObject Avatar()
    {
        var o = new SimObject(_id++, "avatar");
        o.AddComponent(new NetTransformState(1024, 18, NetTransformState.RotationMode.Yaw, velocity: true));
        return o;
    }
    public static readonly NetHitShape[] Body = { NetHitShape.Character(1.6f, 0.45f) };
    public static void Kinds(NetReplication r)
    {
        r.RegisterKind("beast", (in NetSpawnInfo i) => Creature(), radius: 2000, zoneGoverned: true, hitShapes: Body);
        r.RegisterKind("avatar", (in NetSpawnInfo i) => Avatar(), radius: 2000, priority: 4, hitShapes: Body);
    }
    public static void Sections(NetRecords rec)
    {
        rec.Define("pieces", () => new NetKeyedSection());
        rec.Define("veg.removed", () => new NetBitSection());
        rec.Define("terrain.edit", () => new NetTerrainSection());
        rec.Define("chests", () => new NetKeyedSection());
        rec.Define("drops", () => new NetKeyedSection());
    }
}

/// <summary>A flat terrain provider (the edits are what is tested).</summary>
sealed class Flat : ITerrainProvider
{
    public int MaskLayers => 0;
    public TerrainBounds Bounds => new(-1024, -1024, 1024, 1024, -50, 50);
    public void Sample(in TerrainGrid grid, Span<float> heights, Span<byte> masks) => heights.Clear();
    public float Height(double x, double z) => 0;
}

/// <summary>A tap between SecureTransport and NetSim that counts the real datagrams (encrypted, with the UDP header).</summary>
sealed class Tap : ITransport
{
    private readonly ITransport _inner;
    public long BytesOut, BytesIn, DgOut, DgIn;
    public readonly List<byte[]> Recorded = new(); public bool Record;
    public Tap(ITransport inner) { _inner = inner; }
    public ITransport Inner => _inner;
    public string Name => "tap(" + _inner.Name + ")";
    public NetAddress LocalAddress => _inner.LocalAddress;
    public int MaxDatagramSize => _inner.MaxDatagramSize;
    public void Send(in NetAddress to, ReadOnlySpan<byte> d) { BytesOut += d.Length; DgOut++; if (Record && Recorded.Count < 400) Recorded.Add(d.ToArray()); _inner.Send(to, d); }
    public bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> d) { if (!_inner.TryReceive(out from, out d)) return false; BytesIn += d.Length; DgIn++; return true; }
    public void Dispose() => _inner.Dispose();
}

sealed class Peer
{
    public int Index; public string Name = "";
    public NetSession S = null!; public NetReplication R = null!; public NetZones Z = null!; public NetRecords Rec = null!;
    public SecureTransport Sec = null!; public NetSim? Sim; public Tap? Tap; public UdpTransport Udp = null!;
    public WorldStreamer? Streamer; public TerrainData Terrain = new(new Flat()); public NetTerrainMirror? Mirror;
    public SimObject Root = new(0, "root");
    public NetIdentity? Avatar;
    public Peer() { Terrain.ChunkCacheLimit = 256; }   // E2's height-chunk cache (bounded LRU) kept small in a 30-minute soak
    public bool Host, Alive = true, Crashed, Leaving;
    public Random Rnd = new(1);
    public int RouteSeed;
    public Vector3 AvatarPos; public Vector3? Teleport;
    public double NextAction, NextHit;
    public int Inventory;                                      // chest items taken (confirmed)
    public readonly Dictionary<uint, (int Kind, int A, int B)> Pending = new();   // my ops: seq → (kind, …)
    public readonly Dictionary<uint, Vector3> LastVisual = new();
    public double LastHostTime = double.NaN, ClockStep;   // the client's estimate of the server clock: its step per frame minus the frame
    public double ClockErrMax;
}

sealed class World
{
    public readonly List<Peer> Peers = new();
    public Peer Host = null!;
    public double T = 1000;
    public bool Frozen; public double Tf, FrozenT;
    double RouteT => Frozen || Still ? FrozenT : T;   // players stand still while the world converges (or in the quiet window)
    public bool Still;
    public readonly int NClients, NCreatures;
    public readonly NetMessageRegistry Reg = K.Registry();
    public readonly List<NetIdentity> Creatures = new();
    public readonly Dictionary<int, (double T0, ulong Rng)> Start = new();
    public readonly Dictionary<uint, uint> DamageSent = new();          // netId → damage sent
    public readonly HashSet<uint> Applied = new(); public readonly Queue<(double T, uint Id)> AppliedAge = new(); public long HitsApplied, DuplicateHits, HitsSent;
    public bool Soaking;
    public readonly Dictionary<uint, double> LastHandover = new();
    public long HandoverPops, HandoverFrames, BaselinePops; public double HandoverMaxSpeed, BaselineMaxSpeed;
    public long DoubleAuthorityFrames, ZeroAuthorityFrames, AuthoritySamples; public double MaxGap;
    public readonly Dictionary<uint, double> NoAuthoritySince = new();
    public long ChestStart, ChestLedger; public long DropTakes, DropTakeAccepted; public readonly HashSet<ulong> DropsTaken = new(); public long DoubleDropTakes;
    public readonly List<double> ClockErr = new();
    public readonly List<string> Jumps = new();
    public readonly List<string> ClockSteps = new();
    public readonly List<WeakReference> RetiredRefs = new();
    public readonly List<(string Name, WeakReference W)> RetiredParts = new();
    object? FirstDeparted() { foreach (var (n, w) in RetiredParts) if (n == "session" && w.Target is { } o) return o; return null; }
    int _probes;
    void LeakProbe(string when)
    {
        if (!RetiredParts.Any(x => x.W.IsAlive)) return;
        Gate.Info($"  [{when}] departed holders alive: " + string.Join(", ", RetiredParts.GroupBy(x => x.Name).Select(g => $"{g.Key} {g.Count(x => x.W.IsAlive)}/{g.Count()}")));
        if (_probes++ < 3)
        {
            object? any = FirstDeparted();
            if (any == null) foreach (var (n, w) in RetiredParts) if (w.Target is { } o) { any = o; break; }
            if (any != null) Gate.Info($"  [{when}] path from a static field to a departed {any.GetType().Name}: " + RootWalk.PathTo(any));
        }
    }

    /// <summary>The live managed heap after a full, blocking, compacting collection (LOH included) — no garbage, no fragmentation.</summary>
    static long SettledHeap()
    {
        for (int i = 0; i < 2; i++)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        return GC.GetTotalMemory(false);
    }

    /// <summary>What the heap holds that is bounded by peaks, not by time: socket receive buffers, link-simulator buffers,
    /// record zones and their bytes, terrain edit chunks; and how many departed peers are still reachable (a real leak).</summary>
    string Breakdown()
    {
        var live = Peers.Where(p => p.Alive && !p.Crashed).ToList();
        long udp = live.Sum(p => (long)p.Udp.BuffersAllocated * p.Udp.MaxDatagramSize) >> 10;
        long sim = live.Sum(p => (long)(p.Sim?.StoredBuffers ?? 0) * 1500) >> 10;
        int zones = live.Sum(p => p.Rec.ZoneCount);
        long recBytes = 0;
        foreach (var p in live) foreach (var (x, z) in p.Rec.KnownZones.ToList()) foreach (var n in p.Rec.SectionNames) recBytes += p.Rec.CanonicalBytes(x, z, n).Length;
        long terrain = live.Sum(p => (long)p.Terrain.Edits.ChunkCount);
        int alive = RetiredRefs.Count(w => w.IsAlive);
        return $"udp buffers {udp} KB, sim buffers {sim} KB, record zones {zones} ({recBytes >> 10} KB), terrain chunks {terrain} ({terrain * 8} KB), host zones {Host.Rec.ZoneCount} (evicted {Host.Rec.ZonesEvicted}), departed peers still reachable {alive / 4}/{RetiredRefs.Count / 4}";
    }
    public readonly List<double> Gaps = new();
    public long Rejections, Confirmations;
    private int _nextClient = 1;
    private readonly List<WorldStreamer> _streamerPool = new();

    public World(int nClients, int nCreatures) { NClients = nClients; NCreatures = nCreatures; }

    // ── peers ──

    Peer MakeHost()
    {
        var p = new Peer { Host = true, Name = "server" };
        p.Udp = UdpTransport.Bind(0, IPAddress.Loopback);
        p.Sec = new SecureTransport(p.Udp, new NetSecurity(), isServer: true) { Clock = () => T };
        p.S = new NetSession(p.Sec, Reg, K.Config()) { Clock = () => T };
        p.R = new NetReplication(p.S) { SpawnRoot = p.Root, HitHistory = new NetHitHistory(), RateDistance = 64, MaxRateDivisor = 4 };
        Factory.Kinds(p.R);
        p.Z = new NetZones(p.R, 64f) { OwnRadius = 96, HandoverMargin = 24, HandoverDelay = 1.5 };
        p.Rec = new NetRecords(p.S, p.Z);
        Factory.Sections(p.Rec);
        Wire(p);
        p.S.StartServer("gate server");
        Peers.Add(p);
        return p;
    }

    public Peer AddClient()
    {
        int idx = _nextClient++;
        var p = new Peer { Index = idx, Name = "client" + idx, Rnd = new Random(idx * 31 + 7), RouteSeed = idx };
        p.Udp = UdpTransport.Bind(0, IPAddress.Loopback);
        p.Sim = new NetSim(p.Udp, seed: 100 + idx) { Clock = () => T };
        p.Sim.Set(latencyMs: 35 + idx % 4 * 10, jitterMs: 15, loss: 0.05, duplicate: 0.02, reorder: 0.03);
        p.Tap = new Tap(p.Sim);
        p.Sec = new SecureTransport(p.Tap, new NetSecurity { ExpectedServerFingerprint = Host.Sec.Fingerprint }, isServer: false) { Clock = () => T };
        p.S = new NetSession(p.Sec, Reg, K.Config()) { Clock = () => T };
        p.R = new NetReplication(p.S) { SpawnRoot = p.Root, HitHistory = new NetHitHistory(), GovernedOwnedRate = 10, OwnedRateDistance = 48, AdaptiveInterpolation = true };
        Factory.Kinds(p.R);
        p.Z = new NetZones(p.R, 64f);
        p.Rec = new NetRecords(p.S, p.Z);
        Factory.Sections(p.Rec);
        p.Mirror = new NetTerrainMirror(p.Rec, "terrain.edit", p.Terrain);
        p.Streamer = _streamerPool.Count > 0 ? Pop(_streamerPool) : new WorldStreamer("net-gate") { BudgetMs = 4 };
        if (p.Streamer.Layers.Count == 0) p.Streamer.Add(p.Z.CreateInterestLayer(radius: 160));
        else ((StreamLayer<NetZoneSlot>)p.Streamer.Layers[0]).Build = (c, d, b) => { p.Z.Subscribe(c.X, c.Z); return true; };
        if (p.Streamer.Layers[0] is StreamLayer<NetZoneSlot> zl) zl.Release = (c, d) => p.Z.Unsubscribe(c.X, c.Z);
        p.AvatarPos = Route(p, T);
        p.Streamer.SetFocus(p.AvatarPos);
        Wire(p);
        p.S.Connect(NetAddress.FromEndPoint(new IPEndPoint(IPAddress.Loopback, Host.Udp.Port)), p.Name);
        Peers.Add(p);
        return p;
    }

    static WorldStreamer Pop(List<WorldStreamer> l) { var s = l[^1]; l.RemoveAt(l.Count - 1); return s; }

    void Wire(Peer p)
    {
        p.R.InputReceived += (id, from, body) =>
        {
            var b = id.Owner.GetComponent<Beast>();
            if (b == null || body.Length < 5) return;
            uint hit = BitConverter.ToUInt32(body), dmg = body[4];
            // every hit id once (a duplicate would come within seconds: the set keeps the last minute)
            if (!Applied.Add(hit)) { DuplicateHits++; return; }
            AppliedAge.Enqueue((T, hit)); HitsApplied++;
            while (AppliedAge.Count > 0 && T - AppliedAge.Peek().T > 60) Applied.Remove(AppliedAge.Dequeue().Id);
            b.Hp.Value = b.Hp.Value > dmg ? b.Hp.Value - dmg : K.MaxHp;
            b.Damage.Value += dmg;
        };
        p.R.AuthorityChanged += (id, gained) =>
        {
            if (!gained || id.Owner.GetComponent<Beast>() is not { } b) return;
            double now = p.S.HostTime;
            if (b.Restart) { b.Restart = false; b.SimTime = Math.Floor(now / K.Dt) * K.Dt; }
            b.Advance(Frozen ? Math.Min(now, Tf) : now);   // catch up the hand-over gap now: the jump is smoothed with the rest
        };
        p.Rec.Rejected += (seq, zx, zz, sec) => { Rejections++; p.Pending.Remove(seq); };
        p.Rec.Confirmed += seq =>
        {
            Confirmations++;
            if (!p.Pending.Remove(seq, out var what)) return;
            if (what.Kind == 1) p.Inventory++;                                    // a chest item taken
            if (what.Kind == 2) { DropTakeAccepted++; if (!DropsTaken.Add(((ulong)(uint)what.A << 32) | (uint)what.B)) DoubleDropTakes++; }
        };
        if (p.Host)
        {
            p.Rec.Validate = (from, zx, zz, sec, cur, op) =>
            {
                if (sec != "chests" || cur is not NetKeyedSection cs) return true;
                var r = new NetReader(op);
                if (r.ReadByte() != NetKeyedSection.OSwap) return true;
                ulong key = r.ReadVarUInt(); uint exp = r.ReadUInt32(); var nv = r.ReadBytes(64);
                if (r.Failed || cs.CrcOf(key) != exp || !cs.TryGet(key, out var old)) return true;   // the section refuses a stale one itself
                int a = 0, b = 0; foreach (byte x in old) a += x; foreach (byte x in nv) b += x;
                if (b > a) return false;                                                           // never more items than were there
                ChestLedger += a - b;
                return true;
            };
            p.R.HandedOver += (id, from, to, forced) => LastHandover[id.NetId] = T;
            p.S.PlayerJoined += pl => { if (pl.IsLocal) return; var a = Factory.Avatar(); a.Transform.Position = new Vector3(0, 0, 0); p.R.Spawn(a, "avatar", pl, NetAuthority.Owner); };
        }
        else
        {
            p.R.Spawned += id => { ClientSpawns++; p.LastVisual.Remove(id.NetId); if (id.Kind == "avatar" && id.IsLocallyOwned) { p.Avatar = id; id.Owner.Transform.Position = p.AvatarPos; } };
            p.R.Despawned += id => p.LastVisual.Remove(id.NetId);
        }
    }

    // ── routes: clusters that cross zones and each other ──

    static Vector3 Route(Peer p, double t)
    {
        if (p.Teleport is { } tp) return tp;
        int s = p.RouteSeed;
        double ang = (s % 5) * 1.256 + t * (0.035 + (s % 3) * 0.01) * (s % 2 == 0 ? 1 : -1);
        float r = 90 + (s % 4) * 45;
        float cx = (s % 3 - 1) * 110f, cz = ((s / 3) % 3 - 1) * 110f;
        return new Vector3(cx + r * (float)Math.Cos(ang), 0, cz + r * (float)Math.Sin(ang));
    }

    // ── the frame ──

    public long NetAlloc;   // bytes allocated inside the engine's net calls (sessions, transports, replication, zones, records, streamers)
    public long AllocUpdate, AllocZonesRecords, AllocRepl, AllocFlush, AllocStream, ClientSpawns;

    public void Frame(bool act)
    {
        T += K.Dt;
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        foreach (var p in Peers) if (p.Alive && !p.Crashed) p.S.Update();
        long au = GC.GetAllocatedBytesForCurrentThread() - a0;
        NetAlloc += au; AllocUpdate += au;
        // game: the server simulates its creatures; clients move avatars, stream interest, simulate theirs, act
        foreach (var p in Peers)
        {
            if (!p.Alive || p.Crashed) continue;
            double now = p.S.HostTime;
            double until = Frozen ? Math.Min(now, Tf) : now;
            if (p.Host) { foreach (var id in Creatures) if (id.HasAuthority) id.Owner.GetComponent<Beast>()!.Advance(until); }
            else if (p.S.IsConnected)
            {
                var np = Route(p, RouteT);
                var vel = (np - p.AvatarPos) / (float)K.Dt;
                p.AvatarPos = np;
                if (p.Avatar != null) p.Avatar.Owner.Transform.Position = np;
                if (!p.Leaving)
                {
                    long s0 = GC.GetAllocatedBytesForCurrentThread();
                    p.Streamer!.SetFocus(np, vel.LengthSquared() > 1e-4f ? Vector3.Normalize(vel) : Vector3.UnitZ, vel); p.Streamer.Update((float)K.Dt);
                    long sa = GC.GetAllocatedBytesForCurrentThread() - s0; NetAlloc += sa; AllocStream += sa;
                }
                foreach (var id in p.R.ClientObjects)
                    if (id.Kind == "beast" && id.HasAuthority) id.Owner.GetComponent<Beast>()!.Advance(until);
                if (act && !p.Leaving) Act(p, now);
            }
        }
        foreach (var p in Peers)
        {
            if (!p.Alive || p.Crashed) continue;
            long b0 = GC.GetAllocatedBytesForCurrentThread();
            if (p.Host) p.Z.Update();
            p.Rec.Update();
            long b1 = GC.GetAllocatedBytesForCurrentThread();
            p.R.Update();
            long b2 = GC.GetAllocatedBytesForCurrentThread();
            p.S.Flush();
            long b3 = GC.GetAllocatedBytesForCurrentThread();
            AllocZonesRecords += b1 - b0; AllocRepl += b2 - b1; AllocFlush += b3 - b2; NetAlloc += b3 - b0;
        }
        Observe();
    }

    void Act(Peer p, double now)
    {
        // hits on a creature within 40 m (entity inputs to its authority, wherever that is)
        if (now >= p.NextHit)
        {
            p.NextHit = now + 0.4 + p.Rnd.NextDouble() * 0.4;
            NetIdentity? best = null; float bd = 40;
            foreach (var id in p.R.ClientObjects)
            {
                if (id.Kind != "beast") continue;
                float d = Vector3.Distance(id.Owner.Transform.Position, p.AvatarPos);
                if (d < bd && p.Rnd.Next(3) == 0) { bd = d; best = id; }
            }
            if (best != null)
            {
                uint hit = (uint)(p.Index << 22) | (uint)(HitsSent & 0x3FFFFF);
                byte dmg = (byte)(1 + p.Rnd.Next(3));
                Span<byte> body = stackalloc byte[5];
                BitConverter.TryWriteBytes(body, hit); body[4] = dmg;
                p.R.SendInput(best, body);
                HitsSent++;
                DamageSent[best.NetId] = (DamageSent.TryGetValue(best.NetId, out var dd) ? dd : 0) + dmg;
            }
        }
        if (now < p.NextAction) return;
        p.NextAction = now + 0.8 + p.Rnd.NextDouble() * 1.2;
        var (zx, zz) = p.Z.ZoneOf(p.AvatarPos);
        if (!p.Rec.IsSynced(zx, zz)) return;
        int roll = p.Rnd.Next(100);
        if (Soaking && roll < 30) roll = roll < 15 ? roll : 30 + (roll - 15);   // the soak keeps the piece count level: as many takes as inserts
        if (roll < 30)
        {
            ulong key = p.Rec.NewKey();
            if (key == 0) return;
            Span<byte> v = stackalloc byte[24];
            p.Rnd.NextBytes(v);
            var w = NetWriter.Rent(64);
            try { NetKeyedSection.OpInsert(ref w, key, v); p.Rec.Submit(zx, zz, "pieces", w.WrittenSpan); } finally { w.Dispose(); }
        }
        else if (roll < 42)
        {
            var sec = p.Rec.Get<NetKeyedSection>(zx, zz, "pieces");
            if (sec == null || sec.Count == 0) return;
            ulong key = sec.Keys.ElementAt(p.Rnd.Next(sec.Count));
            var w = NetWriter.Rent(32);
            try { NetKeyedSection.OpTake(ref w, key); p.Rec.Submit(zx, zz, "pieces", w.WrittenSpan); } finally { w.Dispose(); }
        }
        else if (roll < 62)
        {
            // the soak digs in the 3 × 3 central zones only: E2 keeps a dense 8 KB chunk per edited 32 m square, so digging all over
            // the map grows the world's data on every peer — the soak measures leaks, not a world being built
            if (Soaking && (Math.Abs(zx) > 1 || Math.Abs(zz) > 1)) return;
            double x = p.AvatarPos.X + p.Rnd.NextDouble() * 8 - 4, z = p.AvatarPos.Z + p.Rnd.NextDouble() * 8 - 4;
            var mode = p.Rnd.Next(3) switch { 0 => TerrainEditMode.Lower, 1 => TerrainEditMode.Raise, _ => TerrainEditMode.Smooth };
            var e = new TerrainEdit(x, z, 2.5, mode, 0.35f);
            if (p.Rnd.Next(4) == 0) e.PaintChannel = p.Rnd.Next(3);
            if (p.Terrain.Edit(e) > 0) p.Mirror!.Submit(x, z, 2.5);
        }
        else if (roll < 72)
        {
            var w = NetWriter.Rent(32);
            try { NetBitSection.OpTestAndSet(ref w, p.Rnd.Next(4), p.Rnd.Next(200)); p.Rec.Submit(zx, zz, "veg.removed", w.WrittenSpan); } finally { w.Dispose(); }
        }
        else if (roll < 90)
        {
            // chests (three per central zone, 16 slots): move one item between slots, or take one (compare-and-set on the value)
            if (Math.Abs(zx) > 2 || Math.Abs(zz) > 2) return;
            var sec = p.Rec.Get<NetKeyedSection>(zx, zz, "chests");
            if (sec == null || sec.Count == 0) return;
            ulong key = sec.Keys.ElementAt(p.Rnd.Next(sec.Count));
            if (!sec.TryGet(key, out var cur) || cur.Length != 16) return;
            Span<byte> nv = stackalloc byte[16]; cur.CopyTo(nv);
            int a = p.Rnd.Next(16); if (nv[a] == 0) return;
            bool take = p.Rnd.Next(3) == 0;
            nv[a]--;
            if (!take) nv[p.Rnd.Next(16)]++;
            var w = NetWriter.Rent(64);
            try { NetKeyedSection.OpSwap(ref w, key, NetKeyedSection.CrcOfValue(cur), nv); p.Rec.Submit(zx, zz, "chests", w.WrittenSpan); } finally { w.Dispose(); }
            if (take) p.Pending[p.Rec.LastSubmitted] = (1, 0, 0);
        }
        else
        {
            // a drop in this zone: everyone near races for it, one wins
            var sec = p.Rec.Get<NetKeyedSection>(zx, zz, "drops");
            if (sec == null || sec.Count == 0) return;
            ulong key = sec.Keys.ElementAt(p.Rnd.Next(sec.Count));
            var w = NetWriter.Rent(32);
            try { NetKeyedSection.OpTake(ref w, key); p.Rec.Submit(zx, zz, "drops", w.WrittenSpan); } finally { w.Dispose(); }
            DropTakes++;
            p.Pending[p.Rec.LastSubmitted] = (2, (int)(uint)(key >> 32), (int)(uint)key);
        }
    }

    /// <summary>Per frame: authority counts, visual continuity, clock error.</summary>
    void Observe()
    {
        // who simulates each creature: exactly one peer (zero only inside a hand-over)
        AuthoritySamples++;
        foreach (var hid in Creatures)
        {
            int n = 0;
            if (hid.HasAuthority) n++;
            foreach (var p in Peers)
            {
                if (p.Host || !p.Alive || p.Crashed) continue;
                var cid = p.R.Find(hid.NetId);
                if (cid != null && cid.HasAuthority) n++;
            }
            if (n > 1) DoubleAuthorityFrames++;
            if (n == 0)
            {
                ZeroAuthorityFrames++;
                if (!NoAuthoritySince.ContainsKey(hid.NetId)) NoAuthoritySince[hid.NetId] = T;
            }
            else if (NoAuthoritySince.Remove(hid.NetId, out var since)) { MaxGap = Math.Max(MaxGap, T - since); if (!Soaking) Gaps.Add(T - since); }
        }
        // the drawn position of every creature on every client: no jump beyond what the creature can move
        foreach (var p in Peers)
        {
            if (p.Host || !p.Alive || p.Crashed || !p.S.IsConnected) continue;
            double ht = p.S.HostTime;
            p.ClockStep = double.IsNaN(p.LastHostTime) ? 0 : ht - p.LastHostTime - K.Dt;
            p.LastHostTime = ht;
            if (Math.Abs(p.ClockStep) > 0.05 && ClockSteps.Count < 6) ClockSteps.Add($"{p.Name} {p.ClockStep * 1000:F0} ms at {T - 1000:F1} s");
            foreach (var id in p.R.ClientObjects)
            {
                if (id.Kind != "beast") continue;
                var ts = id.TransformState!;
                var v = ts.VisualPosition;
                if (p.LastVisual.TryGetValue(id.NetId, out var last))
                {
                    double speed = Vector3.Distance(v, last) / K.Dt;
                    bool near = LastHandover.TryGetValue(id.NetId, out var th) && T - th < 0.8;
                    bool pop = speed * K.Dt > 0.5;   // a visible jump: half a metre in one frame (15 m/s at 30 fps)
                    if (near) { HandoverFrames++; HandoverMaxSpeed = Math.Max(HandoverMaxSpeed, speed); if (pop) HandoverPops++; }
                    else { BaselineMaxSpeed = Math.Max(BaselineMaxSpeed, speed); if (pop) BaselinePops++; }
                    if (pop && Jumps.Count < 8) Jumps.Add($"{p.Name} #{id.NetId} {Vector3.Distance(v, last):F2} m at {T - 1000:F1} s (near hand-over {near}, owned {id.HasAuthority}, smoothing {ts.Smoothing}, extrapolating {ts.Extrapolating}, buffered {ts.Buffered}, {Vector3.Distance(v, p.AvatarPos):F0} m from the player, clock step this frame {p.ClockStep * 1000:F1} ms, newest state {(p.S.HostTime - ts.NewestTime) * 1000:F0} ms old, extra delay {ts.ExtraDelay * 1000:F0} ms, snap: {ts.LastSnap})");
                }
                p.LastVisual[id.NetId] = v;
            }
            if (!Soaking && p.S.ClockSynced && (long)(T * 30) % 30 == 0)
            {
                double e = Math.Abs(p.S.HostTime - Host.S.HostTime);
                ClockErr.Add(e);
            }
        }
    }

    public void Until(Func<bool> cond, double seconds, bool act = false)
    {
        double end = T + seconds;
        while (T < end && !cond()) Frame(act);
    }
    public void For(double seconds, bool act = true) { double end = T + seconds; while (T < end) Frame(act); }

    // ── leave / crash ──

    void LeaveGracefully(Peer p)
    {
        p.Leaving = true;
        p.Streamer!.Clear();                       // unsubscribes every zone (not a candidate any more)
        int n = p.R.ReleaseAuthorities();
        double end = T + 3;
        while (T < end && (p.S.HostConnection?.ReliablePendingBytes ?? 0) > 0) Frame(true);
        For(0.3, true);
        p.S.Disconnect();
        p.Alive = false;
        Retire(p);
        RetiredRefs.Add(new WeakReference(p.S)); RetiredRefs.Add(new WeakReference(p.Rec)); RetiredRefs.Add(new WeakReference(p.R)); RetiredRefs.Add(new WeakReference(p.Terrain));
        foreach (var (pn, o) in new (string, object?)[] { ("peer", p), ("session", p.S), ("replication", p.R), ("zones", p.Z), ("records", p.Rec), ("terrain", p.Terrain), ("mirror", p.Mirror), ("secure", p.Sec), ("sim", p.Sim), ("tap", p.Tap), ("udp", p.Udp), ("root", p.Root) })
            if (o != null) RetiredParts.Add((pn, new WeakReference(o)));
        if (Soaking) Peers.Remove(p);
        Gate.Info($"{p.Name} left gracefully: released {n} creatures first");
    }

    void Crash(Peer p)
    {
        p.Crashed = true;     // it stops answering; the server times it out (forced hand-overs from the last received states)
        Gate.Info($"{p.Name} crashed (no more datagrams)");
    }

    void Retire(Peer p)
    {
        p.Rec.Dispose(); p.Z.Dispose(); p.R.Dispose(); p.Mirror?.Dispose();
        try { p.Sec.Dispose(); } catch { }
        if (p.Streamer != null) { p.Streamer.Clear(); _streamerPool.Add(p.Streamer); p.Streamer = null; }
    }

    // ── the run ──

    public void Run()
    {
        Host = MakeHost();
        // the world's persistent things: 3 chests in each central zone (16 slots × 10 items), creatures
        for (int zx = -2; zx <= 2; zx++) for (int zz = -2; zz <= 2; zz++)
                for (int c = 0; c < 3; c++)
                {
                    var w = NetWriter.Rent(64);
                    Span<byte> v = stackalloc byte[16]; v.Fill(10);
                    try { NetKeyedSection.OpInsert(ref w, Host.Rec.NewKey(), v); Host.Rec.Submit(zx, zz, "chests", w.WrittenSpan); } finally { w.Dispose(); }
                    ChestStart += 160;
                }
        for (int i = 0; i < NCreatures; i++)
        {
            var o = Factory.Creature();
            var b = Beast.Init(o.GetComponent<Beast>()!, i, Host.S.HostTime);
            Start[i] = (b.SimTime, b.Rng);
            b.Advance(b.SimTime);
            Host.Root.AddChild(o);
            Creatures.Add(Host.R.Spawn(o, "beast"));
        }
        var creatureIds = Creatures.Select(c => c.NetId).ToArray();

        // ── join ──
        var sw = Stopwatch.StartNew();
        var cl = new List<Peer>();
        for (int i = 0; i < NClients; i++) cl.Add(AddClient());
        double tj = T;
        Until(() => cl.All(c => c.S.IsConnected && c.Avatar != null && c.Z.LocalSubscribedCount > 0 && c.Z.LocalSubscriptions.All(k => { var (x, z) = NetZones.Unkey(k); return c.Rec.IsSynced(x, z); })), 30);
        double joinT = T - tj;
        Gate.Check("10 clients join through SecureTransport and sync their zones", cl.All(c => c.S.IsConnected) && Host.Sec.HandshakesCompleted >= NClients,
            $"{joinT:F2} s simulated: {Host.Sec.HandshakesCompleted} handshakes (ECDH P-256 + pinned ECDSA identity), {cl.Sum(c => c.Z.LocalSubscribedCount)} zone subscriptions, {Host.Rec.FullResyncs} full resyncs; links: 35–65 ms each way ± 15 ms, 5 % loss, 2 % dup, 3 % reorder");

        // ── main phase: 120 s of play with churn and a walk-away ──
        long rss0 = Process.GetCurrentProcess().WorkingSet64;
        double t0 = T;
        long[] in0 = cl.Select(c => c.Tap!.BytesIn).ToArray(), out0 = cl.Select(c => c.Tap!.BytesOut).ToArray();
        long[] dgIn0 = cl.Select(c => c.Tap!.DgIn).ToArray(), dgOut0 = cl.Select(c => c.Tap!.DgOut).ToArray();
        double bwT0 = T;
        var bwPeers = cl.ToArray();
        int frames = 0; double frameMs = 0;
        long quietAlloc0 = 0, quietAlloc1 = -1; int quietFrames = 0; long quietHandovers0 = 0, quietHandovers1 = 0;
        (long U, long ZR, long R, long F, long S) qa = default, qb = default;
        long qs0 = 0, qs1 = 0;
        bool walked = false, left = false, crashed = false, joinedA = false, joinedB = false;
        Peer? crashedPeer = null;
        uint[] revBefore = Array.Empty<uint>(); long deltaBefore = 0;
        double bwSpan = 0; double[] bwIn = new double[cl.Count], bwOut = new double[cl.Count], bwDgIn = new double[cl.Count], bwDgOut = new double[cl.Count];
        while (T - t0 < 120)
        {
            double t = T - t0;
            var f0 = Stopwatch.GetTimestamp();
            bool quiet = t >= 100 && t < 106;   // a window without edits or hits, players standing: moving creatures and hand-overs only
            if (quiet && !Still) { Still = true; FrozenT = T; }
            if (!quiet && Still) Still = false;
            if (quiet && t >= 100.5 && quietFrames == 0) { quietAlloc0 = NetAlloc; quietHandovers0 = Host.R.Handovers; qa = (AllocUpdate, AllocZonesRecords, AllocRepl, AllocFlush, AllocStream); qs0 = ClientSpawns; }
            if (quiet && t >= 100.5) quietFrames++;
            if (!quiet && quietFrames > 0 && quietAlloc1 < 0) { quietAlloc1 = NetAlloc; quietHandovers1 = Host.R.Handovers; qb = (AllocUpdate, AllocZonesRecords, AllocRepl, AllocFlush, AllocStream); qs1 = ClientSpawns; }
            Frame(act: !quiet);
            frameMs += Stopwatch.GetElapsedTime(f0).TotalMilliseconds; frames++;
            if (!walked && t >= 15) { walked = true; cl[0].Teleport = new Vector3(420, 0, -420); deltaBefore = Host.Rec.DeltaResyncs; }
            if (walked && cl[0].Teleport != null && t >= 32) cl[0].Teleport = null;
            if (t >= 30 && bwSpan == 0)
            {
                // bandwidth window 30 s … 60 s (everyone in play, before the churn)
                bwSpan = -1; bwT0 = T;
                for (int k = 0; k < cl.Count; k++) { in0[k] = cl[k].Tap!.BytesIn; out0[k] = cl[k].Tap!.BytesOut; dgIn0[k] = cl[k].Tap!.DgIn; dgOut0[k] = cl[k].Tap!.DgOut; }
            }
            if (bwSpan < 0 && t >= 60)
            {
                bwSpan = T - bwT0;
                for (int k = 0; k < cl.Count; k++) { bwIn[k] = (cl[k].Tap!.BytesIn - in0[k]) / bwSpan; bwOut[k] = (cl[k].Tap!.BytesOut - out0[k]) / bwSpan; bwDgIn[k] = (cl[k].Tap!.DgIn - dgIn0[k]) / bwSpan; bwDgOut[k] = (cl[k].Tap!.DgOut - dgOut0[k]) / bwSpan; }
            }
            if (!left && t >= 62) { left = true; LeaveGracefully(cl[3]); }
            if (!joinedA && t >= 66) { joinedA = true; cl.Add(AddClient()); }
            if (!crashed && t >= 76) { crashed = true; crashedPeer = cl[5]; Crash(crashedPeer); }
            if (!joinedB && t >= 92) { joinedB = true; cl.Add(AddClient()); }
            // drops: the server drops loot in a random central zone every 2 s
            if (frames % 60 == 0)
            {
                var rng = new Random(frames);
                int zx = rng.Next(-2, 3), zz = rng.Next(-2, 3);
                var w = NetWriter.Rent(32);
                try { NetKeyedSection.OpInsert(ref w, Host.Rec.NewKey(), "loot"u8); Host.Rec.Submit(zx, zz, "drops", w.WrittenSpan); } finally { w.Dispose(); }
            }
        }
        Gate.Info($"main phase: {frames} frames, {frameMs / frames:F2} ms real per frame (server + {cl.Count(c => c.Alive && !c.Crashed)} clients, all sessions, replication, zones, records)");
        long quietBytes = quietAlloc1 - quietAlloc0;
        int qf = Math.Max(1, quietFrames);
        Gate.Info($"allocation in the net calls, quiet window ({quietFrames} frames, {quietHandovers1 - quietHandovers0} hand-overs, creatures moving, players standing, no edits): {quietBytes / qf} B per frame for the server + all clients together " +
                  $"(receive + handlers {(qb.U - qa.U) / qf} — {qs1 - qs0} creatures spawned into the clients' interest meanwhile, each a new object —, zones + records {(qb.ZR - qa.ZR) / qf}, replication {(qb.R - qa.R) / qf}, flush {(qb.F - qa.F) / qf}, streamers {(qb.S - qa.S) / qf})");

        // ── bandwidth ──
        var lines = new List<string>();
        double wireIn = 0, wireOut = 0;
        for (int k = 0; k < bwPeers.Length; k++) { wireIn += bwIn[k] + bwDgIn[k] * 28; wireOut += bwOut[k] + bwDgOut[k] * 28; }
        wireIn /= bwPeers.Length; wireOut /= bwPeers.Length;
        var st = Enumerable.Range(0, Host.R.ClientCount).Select(i => Host.R.GetClientStats(i)).ToArray();
        Gate.Check("bandwidth per client within the budget", bwIn.All(b => b < 72 * 1024),
            $"into each client {bwIn.Min() / 1024:F1}–{bwIn.Max() / 1024:F1} KB/s (avg {bwIn.Average() / 1024:F1}; {wireIn / 1024:F1} KB/s with UDP/IP headers), out {bwOut.Min() / 1024:F1}–{bwOut.Max() / 1024:F1} KB/s (avg {bwOut.Average() / 1024:F1}; {wireOut / 1024:F1} KB/s on the wire); budget 64 KB/s snapshots + records; " +
            $"{bwDgIn.Average():F0} datagrams/s in, {bwDgOut.Average():F0} out; relevant per client {st.Average(s => s.Relevant):F0} objects, {st.Average(s => s.SnapshotBytesPerSec) / 1024:F1} KB/s snapshots");
        Console.WriteLine($"BW_IN_AVG={bwIn.Average():F0} BW_OUT_AVG={bwOut.Average():F0} BW_WIRE_IN={wireIn:F0} BW_WIRE_OUT={wireOut:F0} RELEVANT={st.Average(s => s.Relevant):F0}");

        // ── freeze and converge ──
        Frozen = true; Tf = Host.S.HostTime; FrozenT = T;
        For(10, act: false);
        var live = cl.Where(c => c.Alive && !c.Crashed).ToList();

        // hand-overs
        int sameIds = creatureIds.Count(id => Host.R.Find(id) != null);
        int oneAuth = Creatures.Count(h => (h.HasAuthority ? 1 : 0) + live.Count(p => p.R.Find(h.NetId) is { HasAuthority: true }) == 1);
        var hb = Creatures.Select(h => h.Owner.GetComponent<Beast>()!).ToArray();
        Gate.Check("hand-overs: never two simulators, every creature kept (same net ids, no respawn)", DoubleAuthorityFrames == 0 && sameIds == NCreatures && oneAuth == NCreatures,
            $"{Host.R.Handovers} hand-overs ({Host.R.ForcedHandovers} forced by the crash/timeouts), {Host.Z.OwnerChanges} zone owner changes; frames with two simulators: {DoubleAuthorityFrames} of {AuthoritySamples * NCreatures} creature-frames; " +
            $"no simulator (inside a hand-over) p50 {Pct(Gaps, 0.5) * 1000:F0} ms, p95 {Pct(Gaps, 0.95) * 1000:F0} ms, max {MaxGap * 1000:F0} ms (the crashed client's: the 6 s timeout); net ids unchanged {sameIds}/{NCreatures}; exactly one simulator now {oneAuth}/{NCreatures}");
        // the AI state moved with the authority: every creature is exactly on its reference path (except those re-seeded by a forced hand-over)
        int onPath = 0, forced = 0; double worst = 0;
        for (int i = 0; i < NCreatures; i++)
        {
            var hbeast = hb[i];
            if (hbeast.ForcedHandovers > 0 || ForcedAnywhere(hbeast.Idx.Value, live)) { forced++; continue; }
            var (ts0, rng) = Start[i];
            var b = Beast.Init(new Beast(), i, ts0);
            var pos = b.Pos; var tgt = b.Target; double simT = ts0; ulong r = b.Rng;
            while (simT + K.Dt <= Tf + 1e-9) { simT += K.Dt; Beast.Step(ref r, ref pos, ref tgt, b.Speed, (float)K.Dt); }
            var cur = Host.R.Find(creatureIds[i])!.Owner.Transform.Position;
            double err = Vector3.Distance(cur, pos);
            worst = Math.Max(worst, err);
            if (err < 0.02) onPath++;
        }
        int blobs = hb.Sum(b => b.Blobs) + live.Sum(p => p.R.ClientObjects.Where(o => o.Kind == "beast").Sum(o => o.Owner.GetComponent<Beast>()!.Blobs));
        Gate.Check("hand-overs carry the AI state: every creature continues its exact path", onPath == NCreatures - forced,
            $"{onPath} of {NCreatures - forced} creatures within 2 cm of the reference path after {T - t0:F0} s ({forced} re-seeded by forced hand-overs, excluded); worst {worst * 100:F1} cm; {blobs} hand-over blobs read");
        // inputs: every hit applied exactly once, across hand-overs
        long dmgSent = DamageSent.Values.Sum(v => (long)v), dmgApplied = 0; int dmgOk = 0;
        foreach (var h in Creatures)
        {
            uint d = h.Owner.GetComponent<Beast>()!.Damage.Value; dmgApplied += d;
            if (d == (DamageSent.TryGetValue(h.NetId, out var s) ? s : 0)) dmgOk++;
        }
        Gate.Check("entity inputs (hits) reach the authority exactly once across hand-overs", DuplicateHits == 0 && dmgOk >= NCreatures - forced,
            $"{HitsSent} hits sent, {HitsApplied} applied, duplicates {DuplicateHits}; damage sent {dmgSent}, applied {dmgApplied}; per creature equal {dmgOk}/{NCreatures} (forced ones may lose the hits in flight at a crash); host forwarded {Host.R.InputsForwarded}, dropped {Host.R.InputsDropped}");
        if (Jumps.Count > 0) Gate.Info("jumps: " + string.Join(" | ", Jumps));
        if (ClockSteps.Count > 0) Gate.Info("client clock steps > 50 ms: " + string.Join(", ", ClockSteps));
        Gate.Check("no visual pop: drawn positions continuous, at hand-overs and everywhere else", HandoverPops == 0 && BaselinePops == 0,
            $"in the 0.8 s after a hand-over: {HandoverFrames} creature-frames on clients, max apparent speed {HandoverMaxSpeed:F2} m/s (creatures ≤ {K.CreatureSpeedMax} m/s, smoothing ≤ 6 m/s on top), frames jumping > 0.5 m: {HandoverPops}; " +
            $"elsewhere (relevancy edges, far objects at a few Hz, late states) max {BaselineMaxSpeed:F2} m/s, jumps {BaselinePops}");

        // interest = the streamer's zones; each client holds exactly its relevant creatures
        int setsOk = 0; var setInfo = new List<string>();
        foreach (var p in live)
        {
            var player = Host.S.Players.FirstOrDefault(q => q.Id == p.S.LocalPlayer!.Id);
            if (player == null) continue;
            var want = Creatures.Where(h => Host.R.IsRelevantTo(h, player)).Select(h => h.NetId).ToHashSet();
            var have = p.R.ClientObjects.Where(o => o.Kind == "beast").Select(o => o.NetId).ToHashSet();
            var byZone = Creatures.Where(h => p.Z.IsSubscribed(Host.Z.ZoneOf(h.Owner.Transform.Position).Zx, Host.Z.ZoneOf(h.Owner.Transform.Position).Zz)).Count();
            if (want.SetEquals(have) && Math.Abs(byZone - have.Count) <= Math.Max(2, have.Count / 20)) setsOk++;
            setInfo.Add($"{have.Count}");
        }
        Gate.Check("interest: each client holds exactly the creatures of its streamer's zones", setsOk == live.Count,
            $"{setsOk}/{live.Count} clients equal the server's relevant set; creatures per client {string.Join(", ", setInfo)}; zones per client {string.Join(", ", live.Select(p => p.Z.LocalSubscribedCount))} (WorldStreamer layer, 160 m)");

        // records: byte-equal on every synced peer
        int zones = 0, compared = 0, mismatched = 0; var bad = new List<string>();
        foreach (var (zx, zz) in Host.Rec.KnownZones.ToList())
        {
            zones++;
            foreach (var p in live)
            {
                if (!p.Rec.IsSynced(zx, zz)) continue;
                foreach (var name in Host.Rec.SectionNames)
                {
                    compared++;
                    if (!Host.Rec.CanonicalBytes(zx, zz, name).AsSpan().SequenceEqual(p.Rec.CanonicalBytes(zx, zz, name))) { mismatched++; if (bad.Count < 5) bad.Add($"{p.Name} {zx},{zz} {name} rev {p.Rec.RevisionOf(zx, zz)}/{Host.Rec.RevisionOf(zx, zz)}"); }
                }
            }
        }
        int pieces = Host.Rec.KnownZones.Sum(z => Host.Rec.GetConfirmed<NetKeyedSection>(z.Zx, z.Zz, "pieces")?.Count ?? 0);
        int bits = Host.Rec.KnownZones.Sum(z => Host.Rec.GetConfirmed<NetBitSection>(z.Zx, z.Zz, "veg.removed")?.CountBits() ?? 0);
        Gate.Check("building, digging, felling converge: byte-equal record stores on every peer", mismatched == 0 && compared > 100 && Host.Rec.OpsApplied > 500,
            $"{compared} (zone, section) pairs compared over {zones} zones, {mismatched} differ {string.Join("; ", bad)}; server: {Host.Rec.OpsApplied} ops applied, {Host.Rec.OpsRejected} refused, {pieces} pieces, {bits} trees removed; clients: {live.Sum(p => p.Rec.Rebuilds)} speculative rebuilds, {Rejections} rollbacks, {Confirmations} confirmations");
        // terrain mirrors: every client's TerrainData holds E2's own chunk bytes equal to the section's
        int tChunks = 0, tBad = 0;
        foreach (var (zx, zz) in Host.Rec.KnownZones.ToList())
        {
            var hs = Host.Rec.GetConfirmed<NetTerrainSection>(zx, zz, "terrain.edit");
            if (hs == null || hs.IsEmpty) continue;
            for (int j = 0; j < hs.ChunksPerEdge; j++) for (int i = 0; i < hs.ChunksPerEdge; i++)
                {
                    var hb2 = hs.ChunkBytes(i, j);
                    if (hb2 == null) continue;
                    var (cx, cz) = hs.ChunkIndex(i, j);
                    foreach (var p in live)
                    {
                        if (!p.Rec.IsSynced(zx, zz)) continue;
                        tChunks++;
                        var mine = p.Terrain.Edits.SaveChunk(cx, cz);
                        if (mine == null || !mine.AsSpan().SequenceEqual(hb2)) tBad++;
                    }
                }
        }
        Gate.Check("terrain edits: every client's TerrainData equals the records (E2's chunk bytes)", tBad == 0 && tChunks > 20,
            $"{tChunks} (client, 32 m edit chunk) pairs, {tBad} differ; strokes are applied locally at once (TerrainData.Edit) and shared as absolute points; {live.Sum(p => p.Mirror!.PointsWritten)} points written by the mirrors");
        // conservation and arbitration
        long chestNow = 0;
        foreach (var (zx, zz) in Host.Rec.KnownZones.ToList())
        {
            var cs = Host.Rec.GetConfirmed<NetKeyedSection>(zx, zz, "chests");
            if (cs == null) continue;
            foreach (var k in cs.Keys) { cs.TryGet(k, out var v); foreach (byte b in v) chestNow += b; }
        }
        long taken = cl.Sum(p => (long)p.Inventory);
        Gate.Check("containers: no item duplicated or lost (compare-and-set ops)", chestNow + ChestLedger == ChestStart && taken <= ChestLedger,
            $"chests {chestNow} + taken {ChestLedger} = {chestNow + ChestLedger} (start {ChestStart}); the takers were told of {taken} (the rest: a client that left or crashed before the answer); stale moves are refused and rolled back on the mover");
        Gate.Check("drops: one winner each (take is arbitrated by the host)", DoubleDropTakes == 0 && DropTakeAccepted > 0,
            $"{DropTakes} take attempts, {DropTakeAccepted} won, two winners for one drop: {DoubleDropTakes}");
        Gate.Check("resyncs: entering a zone gets its records, coming back gets only the missed ops", Host.Rec.FullResyncs > 50 && Host.Rec.DeltaResyncs > deltaBefore,
            $"{Host.Rec.FullResyncs} full, {Host.Rec.DeltaResyncs} delta ({Host.Rec.ResyncBytes / 1024} KB); client 0 walked 600 m away for 17 s and back; gap resyncs {live.Sum(p => p.Rec.GapResyncs)}");

        // persistence: the ChunkStore holds the section bytes exactly
        string dir = Path.Combine(Path.GetTempPath(), "bdv_netzones_" + Environment.ProcessId);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        var store = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 1, ChunkSize = 64, RegionChunks = 32 });
        Host.Rec.Bind(store);
        int written = Host.Rec.SaveTo();
        store.Save(); store.Dispose();
        var store2 = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 1, ChunkSize = 64, RegionChunks = 32 });
        foreach (var n in Host.Rec.SectionNames) store2.Section(n);
        int pb = 0, pbad = 0;
        foreach (var (zx, zz) in Host.Rec.KnownZones.ToList())
            foreach (var n in Host.Rec.SectionNames)
            {
                var want = Host.Rec.CanonicalBytes(zx, zz, n);
                bool has = store2.TryGetBytes(zx, zz, n, out var got, out _);
                if (want.Length == 0 && !has) continue;
                pb++;
                if (!has || !got.AsSpan().SequenceEqual(want)) pbad++;
            }
        store2.Dispose();
        Gate.Check("persistence: the ChunkStore section bytes are the records (save → reopen)", pbad == 0 && pb > 50,
            $"{written} zones saved, {pb} sections reloaded, {pbad} differ; a resync sends these same bytes");
        try { Directory.Delete(dir, true); } catch { }

        // clock sync
        ClockErr.Sort();
        Gate.Info($"clock in the 30 Hz rig (every send and receive lands on a 33 ms frame): error p50 {ClockErr[ClockErr.Count / 2] * 1000:F2} ms, p95 {ClockErr[(int)(ClockErr.Count * 0.95)] * 1000:F2} ms, max {ClockErr[^1] * 1000:F2} ms over {ClockErr.Count} samples");

    }

    /// <summary>The soak, called after <see cref="Run"/> returned (no frame of the main phase holds a peer). Unfreezes the world and
    /// churns players; only <see cref="Peers"/> (a field) refers to them, so one that leaves is collectable at once.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public void SoakPhase(int minutes)
    {
        Unfreeze();
        Soak(minutes);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    void Unfreeze()
    {
        Frozen = false;
        foreach (var h in Creatures) { var b = h.Owner.GetComponent<Beast>()!; if (h.HasAuthority) b.SimTime = Math.Floor(Host.S.HostTime / K.Dt) * K.Dt; }
        foreach (var p in Peers)
        {
            if (p.Host || !p.Alive || p.Crashed) continue;
            foreach (var o in p.R.ClientObjects) if (o.Kind == "beast" && o.HasAuthority) { var b = o.Owner.GetComponent<Beast>()!; b.SimTime = Math.Floor(p.S.HostTime / K.Dt) * K.Dt; }
        }
    }

    /// <summary>One leave + one join (its own frame: its locals die with it).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    bool Churn(int n)
    {
        var live = Peers.Where(p => !p.Host && p.Alive && !p.Crashed && !p.Leaving).ToList();
        if (live.Count <= 2) return false;
        LeaveGracefully(live[n % live.Count]);
        AddClient();
        return true;
    }

    static double Pct(List<double> l, double q) { if (l.Count == 0) return 0; var a = l.ToArray(); Array.Sort(a); return a[Math.Min(a.Length - 1, (int)(a.Length * q))]; }

    bool ForcedAnywhere(uint idx, List<Peer> live)
    {
        foreach (var p in live) foreach (var o in p.R.ClientObjects) { if (o.Kind != "beast") continue; var b = o.Owner.GetComponent<Beast>()!; if (b.Idx.Value == idx && b.ForcedHandovers > 0) return true; }
        return false;
    }

    void Soak(int minutes)
    {
        if (minutes <= 0) return;
        Soaking = true;
        Peers.RemoveAll(p => !p.Alive);   // the main phase's departed peer: nothing of the soak may hold one
        var sw = Stopwatch.StartNew();
        double t0 = T;
        // warm-up (caches and logs fill up), then the baseline
        double warm = Math.Clamp(minutes * 60 / 6.0, 60, 300);
        For(warm);
        long mem0 = SettledHeap();
        Gate.Info($"  soak baseline: {mem0 >> 20} MB — {Breakdown()}");
        var c0 = Counters();
        var heap = new List<(double Min, long Mb)> { ((T - t0) / 60, mem0 >> 20) };
        int churns = 0;
        double nextChurn = T + 240;
        while (T - t0 < minutes * 60)
        {
            Frame(act: true);
            if (T >= nextChurn)
            {
                nextChurn = T + 240;
                if (Churn(churns)) churns++;
            }
            if ((long)((T - t0) * 30) % (30 * 60 * 5) == 0)
            {
                long mb = SettledHeap() >> 20;
                heap.Add(((T - t0) / 60, mb));
                Gate.Info($"  soak {(T - t0) / 60:F0} min: {sw.Elapsed.TotalSeconds:F0} s real, heap {mb} MB, ops {Host.Rec.OpsApplied}, hand-overs {Host.R.Handovers}, peers {Peers.Count(p => p.Alive && !p.Crashed)} — {Breakdown()}");
                LeakProbe($"soak {(T - t0) / 60:F0} min");
            }
        }
        Frozen = true; Tf = Host.S.HostTime; FrozenT = T;   // everyone stands still: no hand-over in flight at the end checks
        For(10, act: false);
        long mem1 = SettledHeap();
        Gate.Info($"  soak end: {mem1 >> 20} MB — {Breakdown()}");
        LeakProbe("soak end");
        if (RetiredParts.Any(x => x.W.IsAlive))
        {
            // held for a while, or for good? (a real-time holder lets go after some seconds; a leak never does)
            var swr = Stopwatch.StartNew();
            while (swr.Elapsed.TotalSeconds < 60 && RetiredParts.Any(x => x.W.IsAlive)) { Thread.Sleep(2000); SettledHeap(); }
            Gate.Info($"  after {swr.Elapsed.TotalSeconds:F0} s of real time doing nothing: departed holders alive {RetiredParts.Count(x => x.W.IsAlive)}");
        }
        heap.Add(((T - t0) / 60, mem1 >> 20));
        var c1 = Counters();
        var liveEnd = Peers.Where(p => !p.Host && p.Alive && !p.Crashed).ToList();
        int mism = 0, comp = 0;
        foreach (var (zx, zz) in Host.Rec.KnownZones.ToList())
            foreach (var p in liveEnd)
            {
                if (!p.Rec.IsSynced(zx, zz)) continue;
                foreach (var n in Host.Rec.SectionNames) { comp++; if (!Host.Rec.CanonicalBytes(zx, zz, n).AsSpan().SequenceEqual(p.Rec.CanonicalBytes(zx, zz, n))) mism++; }
            }
        int oneAuth = Creatures.Count(h => (h.HasAuthority ? 1 : 0) + liveEnd.Count(p => p.R.Find(h.NetId) is { HasAuthority: true }) == 1);
        double growth = (mem1 - mem0) / (double)Math.Max(1, mem0);
        Gate.Check($"soak: {minutes} simulated minutes without leaks", Math.Abs(mem1 - mem0) < 24 << 20 && growth < 0.25 && c1.Bounded(c0) && mism == 0 && oneAuth == NCreatures && DoubleAuthorityFrames == 0,
            $"{sw.Elapsed.TotalSeconds:F0} s real; managed heap after the {warm / 60:F0}-min warm-up {mem0 >> 20} → {mem1 >> 20} MB ({growth * 100:+0.0;-0.0} %; samples {string.Join(" ", heap.Select(h => $"{h.Min:F0}m:{h.Mb}"))}), {churns} leave/join churns; counters start → end: {c0} → {c1}; " +
            $"records equal {comp - mism}/{comp}; exactly one simulator {oneAuth}/{NCreatures}; {Host.R.Handovers} hand-overs, {Host.Rec.OpsApplied} ops in all");
    }

    record Ctr(int Connections, int SecurePeers, int Objects, int Zones, int PendingOps, int Queued, int Handing, int HitTracks, int Smoothing)
    {
        public bool Bounded(Ctr a) => Connections <= a.Connections + 1 && SecurePeers <= a.SecurePeers + 2 && Objects <= a.Objects + 2 && Zones <= a.Zones + 64
                                      && PendingOps <= 64 && Queued <= 64 && Handing <= 32 && HitTracks <= a.HitTracks + 4 && Smoothing <= 200;
        public override string ToString() => $"conn {Connections}, secure {SecurePeers}, objects {Objects}, zones {Zones}, pending {PendingOps}, resyncs queued {Queued}, hand-overs {Handing}, hit tracks {HitTracks}";
    }

    Ctr Counters() => new(Host.S.Connections.Count, Host.Sec.PeerCount, Host.R.ObjectCount, Host.Rec.ZoneCount,
        Peers.Where(p => !p.Host && p.Alive && !p.Crashed).Sum(p => p.Rec.PendingOps), Host.Rec.QueuedResyncs, Host.R.HandoversInProgress, Host.R.HitHistory!.Count,
        Peers.Where(p => p.Alive && !p.Crashed).Sum(p => p.R.SmoothingCount));
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  security
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

static class Security
{
    public static void Run()
    {
        double T = 1000;
        var reg = K.Registry(); reg.RegisterRaw(100, "chat", NetChannel.ReliableOrdered);
        var sudp = UdpTransport.Bind(0, IPAddress.Loopback);
        var ident = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var ssec = new SecureTransport(sudp, new NetSecurity { Identity = ident }, isServer: true) { Clock = () => T };
        var host = new NetSession(ssec, reg, K.Config()) { Clock = () => T };
        string heard = "";
        host.OnRaw(100, (NetPlayer f, ref NetReader r) => heard = r.ReadString() ?? "");
        host.StartServer("sec");
        var addr = sudp.LocalAddress.WithPort(sudp.Port);
        NetSession Client(string name, string? pin, out SecureTransport sec, out Tap tap)
        {
            var u = UdpTransport.Bind(0, IPAddress.Loopback);
            tap = new Tap(u) { Record = true };
            sec = new SecureTransport(tap, new NetSecurity { ExpectedServerFingerprint = pin }, false) { Clock = () => T };
            var s = new NetSession(sec, reg, K.Config()) { Clock = () => T };
            s.Connect(addr, name);
            return s;
        }
        var good = Client("PlaintextMarker-Ragna", ssec.Fingerprint, out var gsec, out var gtap);
        var bad = Client("Mallory", "00" + ssec.Fingerprint![2..], out var bsec, out var btap);
        string? failWhy = null; bsec.HandshakeFailed += (a, why) => failWhy = why;
        void Step(int n) { for (int i = 0; i < n; i++) { T += 1 / 60.0; host.Update(); good.Update(); bad.Update(); host.Flush(); good.Flush(); bad.Flush(); Thread.Sleep(0); } }
        var sw = Stopwatch.StartNew();
        while ((!good.IsConnected || failWhy == null) && sw.Elapsed.TotalSeconds < 10) Step(5);
        good.SendRawToHost(100, Encoding.UTF8.GetBytes("\u0011PlaintextMarker-chat"));
        Step(30);
        Gate.Check("security: a pinned server identity connects; a wrong pin is refused", good.IsConnected && !bad.IsConnected && failWhy != null && gsec.ServerFingerprintOf(addr) == ssec.Fingerprint,
            $"good client joined (server {ssec.Fingerprint![..16]}…), wrong pin: '{failWhy}' (identity mismatches {bsec.IdentityMismatches}); chat heard '{heard}'");
        // nothing readable on the wire: the name and the chat line went encrypted
        var marker = Encoding.UTF8.GetBytes("PlaintextMarker");
        bool leaked = gtap.Recorded.Any(d => d.AsSpan().IndexOf(marker) >= 0);
        int hello = gtap.Recorded.FirstOrDefault(d => d[0] == 0xC1)?.Length ?? 0;
        Gate.Check("security: datagrams are encrypted (no plaintext on the wire)", !leaked && heard.Contains("PlaintextMarker"),
            $"{gtap.Recorded.Count} datagrams recorded, plaintext marker found in {gtap.Recorded.Count(d => d.AsSpan().IndexOf(marker) >= 0)}; overhead {SecureTransport.Overhead} B per datagram; hello {hello} B ≥ every server reply (no amplification)");
        // replay and tamper: re-send a captured data datagram, and a flipped copy
        var data = gtap.Recorded.Where(d => d[0] == 0xC5).ToList();
        long rep0 = ssec.Replays, auth0 = ssec.AuthFailures, unk0 = ssec.Unknown;
        int replayed = 0;
        foreach (var d in data.Take(20)) { gtap.Inner.Send(addr, d); replayed++; }
        var t = data[^1].ToArray(); BitConverter.TryWriteBytes(t.AsSpan(5), BitConverter.ToUInt64(t, 5) + 100000); t[^5] ^= 0x40;
        gtap.Inner.Send(addr, t);
        Step(20);
        // a forged second hello (no valid cookie) from another socket, and data from an unknown address
        using var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var forged = new byte[320]; forged[0] = 0xC3; forged[1] = 1; BitConverter.TryWriteBytes(forged.AsSpan(2), 0x53564442u);
        raw.Send(forged, forged.Length, new IPEndPoint(IPAddress.Loopback, sudp.Port));
        raw.Send(data[0], data[0].Length, new IPEndPoint(IPAddress.Loopback, sudp.Port));
        int peers0 = ssec.PeerCount;
        Step(30);
        Gate.Check("security: replays, tampering and spoofed handshakes are dropped", replayed > 0 && ssec.Replays - rep0 == replayed && ssec.AuthFailures - auth0 >= 1 && ssec.CookiesRejected >= 1 && ssec.PeerCount == peers0 && good.IsConnected,
            $"replays dropped {ssec.Replays - rep0} of {replayed}, tampered {ssec.AuthFailures - auth0} of 1, forged cookie hellos {ssec.CookiesRejected}, unknown-address data {ssec.Unknown - unk0}; server peers unchanged ({ssec.PeerCount}); the client stays joined");
        good.Dispose(); bad.Dispose(); host.Dispose();
        gsec.Dispose(); bsec.Dispose(); ssec.Dispose();
    }
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  lag compensation
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

static class LagComp
{
    public static void Run()
    {
        double T = 1000;
        var net = new LoopbackNetwork();
        var reg = K.Registry();
        var host = new NetSession(net.CreateEndpoint(), reg, K.Config()) { Clock = () => T };
        var hr = new NetReplication(host) { HitHistory = new NetHitHistory() };
        Factory.Kinds(hr);
        host.StartServer("lag");
        var sim = new NetSim(net.CreateEndpoint(), 9) { Clock = () => T };
        sim.Set(latencyMs: 60, jitterMs: 12, loss: 0.02);
        var cs = new NetSession(sim, reg, K.Config()) { Clock = () => T };
        var cr = new NetReplication(cs) { HitHistory = new NetHitHistory() };
        Factory.Kinds(cr);
        cs.Connect(host.Transport.LocalAddress, "archer");
        // a target running a 12 m circle at 5 m/s, simulated by the server
        var o = Factory.Avatar(); var target = hr.Spawn(o, "avatar");
        Vector3 At(double t) => new(12 * (float)Math.Cos(t * 5 / 12.0), 0, 12 * (float)Math.Sin(t * 5 / 12.0));
        int rays = 0, rayRewind = 0, rayNow = 0, arcs = 0, arcRewind = 0, arcNow = 0, shots = 0, shotRewind = 0, shotNow = 0;
        var hits = new NetHit[4];
        var projectiles = new List<(Vector3 P, Vector3 V, double Lag, double Born)>();
        hr.InputReceived += (id, from, body) =>
        {
            var r = new NetReader(body);
            byte kind = r.ReadByte(); double rt = r.ReadDouble(); var org = r.ReadVector3(); var dir = r.ReadVector3();
            double t = NetHitHistory.RewindTime(rt, host.HostTime, from.Stats.RttMs / 1000, cr.InterpolationDelay);
            if (kind == 0)
            {
                rays++;
                if (hr.HitHistory!.Raycast(org, dir, 40, t, hits) > 0) rayRewind++;
                if (hr.HitHistory.Raycast(org, dir, 40, host.HostTime, hits) > 0) rayNow++;
            }
            else if (kind == 1)
            {
                arcs++;
                if (hr.HitHistory!.OverlapArc(org, dir, 2.2f, 0.35f, -0.5f, 2.2f, t, hits) > 0) arcRewind++;
                if (hr.HitHistory.OverlapArc(org, dir, 2.2f, 0.35f, -0.5f, 2.2f, host.HostTime, hits) > 0) arcNow++;
            }
            else { shots++; projectiles.Add((org, dir * 35f, host.HostTime - t, host.HostTime)); }
        };
        double tStart = T;
        int shotHitR = 0, shotHitN = 0;
        var rng = new Random(5);
        Vector3 lastSeen = default; Vector3 seenVel = default;
        while (T - tStart < 40)
        {
            T += 1 / 60.0;
            host.Update(); cs.Update();
            o.Transform.Position = At(host.HostTime);
            // the server's projectiles: each step tests the target where the shooter saw it (now − its lag), and where it is now
            for (int i = projectiles.Count - 1; i >= 0; i--)
            {
                var (p, v, lag, born) = projectiles[i];
                var p1 = p + v * (1 / 60f);
                bool hR = hr.HitHistory!.SweepSphere(p, p1, 0.05f, host.HostTime - lag, hits) > 0;
                bool hN = hr.HitHistory.SweepSphere(p, p1, 0.05f, host.HostTime, hits) > 0;
                if (hR) shotHitR++;
                if (hN) shotHitN++;
                if (hR || hN || host.HostTime - born > 1.5) { if (hR) shotRewind++; if (hN) shotNow++; projectiles.RemoveAt(i); }
                else projectiles[i] = (p1, v, lag, born);
            }
            hr.Update(); cr.Update(); host.Flush(); cs.Flush();
            if (cr.Find(target.NetId) is { } sv) { var sp = sv.Owner.Transform.Position; seenVel = (sp - lastSeen) * 60f; lastSeen = sp; }
            if (T - tStart > 2 && cs.IsConnected && cr.Find(target.NetId) is { } seen && rng.Next(6) == 0)
            {
                // the client aims at what it SEES (the interpolated target at its render time)
                double rt = seen.TransformState is { PresentedTime: var pt } && !double.IsNaN(pt) ? pt : cr.RenderTime;   // the time the client draws THIS object at
                var tp = seen.Owner.Transform.Position + new Vector3(0, 1.0f, 0);
                int kind = rng.Next(3);
                Vector3 org, dir;
                if (kind == 1)
                {
                    // melee: standing 1.6 m from what it sees, swinging at it
                    var away = Vector3.Normalize(new Vector3(tp.X, 0, tp.Z)); org = new Vector3(tp.X, 0, tp.Z) + away * 1.6f; dir = -away;
                }
                else
                {
                    org = new Vector3(0, 1.2f, 0);   // the archer stands at the centre of the target's 12 m circle
                    dir = Vector3.Normalize(tp - org);
                    // the arrow flies 35 m/s: aim where the target will be when it arrives (as the shooter sees it move)
                    if (kind == 2) { float tt = Vector3.Distance(org, tp) / 35f; dir = Vector3.Normalize(tp + seenVel * tt - org); }
                }
                var w = NetWriter.Rent(64);
                try { w.WriteByte((byte)kind); w.WriteDouble(rt); w.WriteVector3(org); w.WriteVector3(dir); cr.SendInput(seen, w.WrittenSpan); }
                finally { w.Dispose(); }
            }
        }
        double rttMs = cs.HostConnection?.Stats.RttMs ?? 0;
        Gate.Check("lag compensation: hitscan and melee hit what the attacker saw (rewind)", rays > 50 && rayRewind >= rays * 0.95 && arcs > 50 && arcRewind >= arcs * 0.95 && rayNow < rays * 0.5,
            $"RTT {rttMs:F0} ms + 100 ms interpolation, target 5 m/s: rays {rayRewind}/{rays} with rewind vs {rayNow}/{rays} at the server's now; melee arcs {arcRewind}/{arcs} vs {arcNow}/{arcs}");
        Gate.Check("lag compensation: projectiles stepped against the shooter's past (lag offset)", shots > 50 && shotRewind >= shots * 0.9,
            $"{shotRewind}/{shots} arrows hit with the shooter's lag ({shotNow}/{shots} against the present)");
        cs.Dispose(); host.Dispose();
    }
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  clock sync (fine time steps: what the estimate is worth, not the 30 Hz rig's frame quantization)
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

static class ClockSync
{
    public static void Run()
    {
        var all = new List<double>();
        foreach (var (lat, jit, loss) in new[] { (40.0, 20.0, 0.05), (90.0, 40.0, 0.10) })
        {
            double T = 5000;
            var net = new LoopbackNetwork();
            var reg = K.Registry();
            var host = new NetSession(net.CreateEndpoint(), reg, K.Config()) { Clock = () => T };
            host.StartServer("clock");
            var sim = new NetSim(net.CreateEndpoint(), 3) { Clock = () => T };
            sim.Set(latencyMs: lat, jitterMs: jit, loss: loss);
            var cs = new NetSession(sim, reg, K.Config()) { Clock = () => T };
            cs.Connect(host.Transport.LocalAddress, "clock");
            var errs = new List<double>();
            for (int i = 0; i < 20000; i++)   // 40 s in 2 ms steps
            {
                T += 0.002;
                host.Update(); cs.Update(); host.Flush(); cs.Flush();
                if (i > 2500 && i % 50 == 0 && cs.ClockSynced) errs.Add(Math.Abs(cs.HostTime - host.HostTime));
            }
            errs.Sort(); all.AddRange(errs);
            Gate.Info($"clock: {lat:F0} ± {jit:F0} ms each way, {loss * 100:F0} % loss: error p50 {errs[errs.Count / 2] * 1000:F2} ms, p95 {errs[(int)(errs.Count * 0.95)] * 1000:F2} ms, max {errs[^1] * 1000:F2} ms");
            cs.Dispose(); host.Dispose();
        }
        all.Sort();
        Gate.Check("clock sync: a client's estimate of the server clock under jitter and loss", all.Count > 500 && all[(int)(all.Count * 0.95)] < 0.010,
            $"p95 {all[(int)(all.Count * 0.95)] * 1000:F2} ms, max {all[^1] * 1000:F2} ms over {all.Count} samples (2 ms steps; the 30 Hz rig adds up to half a frame); every timestamp (snapshots, inputs, rewinds) uses it — 10 ms is 5 cm of a running creature");
    }
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  diagnostics: CPU load, and who roots an object (a reflection walk from every static field)
// ═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════

static class Stress
{
    public static int Threads;
    static volatile bool _stop;
    static readonly List<Thread> _t = new();
    public static void Start()
    {
        for (int i = 0; i < Threads; i++)
        {
            var t = new Thread(() => { double x = 1; long n = 0; while (!_stop) { x = Math.Sqrt(x + n++); if ((n & 0xFFFFF) == 0) _ = new byte[64]; } }) { IsBackground = true, Name = "stress" };
            t.Start(); _t.Add(t);
        }
        if (Threads > 0) Console.WriteLine($"  [stress] {Threads} CPU-burning threads");
    }
    public static void Stop() { _stop = true; foreach (var t in _t) t.Join(1000); }
}

static class RootWalk
{
    static readonly Dictionary<Type, System.Reflection.FieldInfo[]> _fields = new();
    static System.Reflection.FieldInfo[] Fields(Type t)
    {
        if (_fields.TryGetValue(t, out var f)) return f;
        var l = new List<System.Reflection.FieldInfo>();
        for (var x = t; x != null && x != typeof(object); x = x.BaseType)
            foreach (var fi in x.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                if (!fi.FieldType.IsPrimitive && !fi.FieldType.IsPointer && fi.FieldType != typeof(string) && !fi.FieldType.IsEnum) l.Add(fi);
        return _fields[t] = l.ToArray();
    }
    static bool Skip(Type t) => t.IsPrimitive || t == typeof(string) || typeof(System.Reflection.MemberInfo).IsAssignableFrom(t) || typeof(System.Reflection.Assembly).IsAssignableFrom(t) || t.IsPointer || t.IsEnum || t == typeof(System.Reflection.Module);

    /// <summary>BFS from the static fields of every loaded type to <paramref name="target"/>; the chain of fields, or "not from a
    /// static" (then a thread stack or a GC handle holds it).</summary>
    public static string PathTo(object target)
    {
        var parent = new Dictionary<object, (object? From, string Via)>(ReferenceEqualityComparer.Instance);
        var q = new Queue<object>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type[] types; try { types = asm.GetTypes(); } catch { continue; }
            foreach (var t in types)
            {
                if (t.IsGenericTypeDefinition) continue;
                System.Reflection.FieldInfo[] sf; try { sf = t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly); } catch { continue; }
                foreach (var f in sf)
                {
                    if (f.IsLiteral || f.FieldType.IsPrimitive || f.FieldType == typeof(string)) continue;
                    object? v; try { v = f.GetValue(null); } catch { continue; }
                    if (v == null || parent.ContainsKey(v)) continue;
                    parent[v] = (null, $"{t.FullName}.{f.Name}");
                    q.Enqueue(v);
                }
            }
        }
        int visited = 0;
        while (q.Count > 0 && visited < 20_000_000)
        {
            var o = q.Dequeue(); visited++;
            if (ReferenceEquals(o, target)) return Chain(parent, o) + $" ({visited} objects walked)";
            var t = o.GetType();
            if (Skip(t)) continue;
            if (o is Array a)
            {
                var et = t.GetElementType()!;
                if (et.IsPrimitive || et == typeof(string) || et.IsEnum) continue;
                int i = 0;
                foreach (var e in a) { if (e != null && !parent.ContainsKey(e)) { parent[e] = (o, $"[{i}]"); q.Enqueue(e); } i++; if (i > 1_000_000) break; }
                continue;
            }
            foreach (var f in Fields(t))
            {
                object? v; try { v = f.GetValue(o); } catch { continue; }
                if (v == null || parent.ContainsKey(v)) continue;
                parent[v] = (o, f.Name);
                q.Enqueue(v);
            }
        }
        return $"not from a static field ({visited} objects walked): a thread stack or a GC handle holds it";
    }
    static string Chain(Dictionary<object, (object? From, string Via)> parent, object o)
    {
        var parts = new List<string>();
        for (object? c = o; c != null && parts.Count < 40; )
        {
            var (from, via) = parent[c];
            parts.Add($"{via} ({c.GetType().Name})");
            c = from;
        }
        parts.Reverse();
        return string.Join(" → ", parts);
    }
}
