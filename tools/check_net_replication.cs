#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [net] Replication gate (docs/native/net.md, Replication): NetIdentity / INetState / snapshots / relevancy / owned objects /
// prediction / engine wiring, on top of the session layer (tools/check_net.cs).
//
//   dotnet run -c Release tools/check_net_replication.cs        (CPU only; simulated time; ~30 s)
//
// Every peer runs in this process over the in-process loopback, on SIMULATED time (60 frames per simulated second), clients
// behind NetSim (10 % loss, 50 ms each way, 10 ms jitter). The frame order is the engine's (NetSession.AttachToEngine):
// session Update → game → replication Update → session Flush.
//
// Checks:
//   1. 2 000 moving objects (circles, full rotation + velocity; a quarter with an anim state) to 4 clients: every client spawns
//      exactly its relevant set, interpolation error at the render time stays small while they move, snapshot bytes per client
//      stay within the budget, and after the objects stop every client converges to the host's state within the quantization
//      bounds (position, rotation, anim fields);
//   2. allocation-free per frame in steady state (host + 4 clients: sessions, NetSim, replication);
//   3. relevancy: a client's focus moves 900 m: the objects there spawn, the old ones despawn; the host's relevant sets follow
//      the radius and hysteresis exactly;
//   4. join in progress: a fifth client gets the live set (automatically, and through WriteLiveSet in the game's join message);
//   5. an owned object (client-authoritative) flows client → host → other clients;
//   6. the veto hook: a teleport is refused, the owner is corrected, nobody else sees it;
//   7. prediction: inputs with sequence numbers, the host echoes the last processed one, the client reconciles and converges;
//   8. the same replication over LoopbackMessageTransport (the Steam shape: explicit acks instead of the packet hook);
//   9. engine wiring (Engine.FrameBegin / FrameEnd drive an attached session and replication) and the Net dev tab.
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using BdvEngine.Net;
using GateKit;

Console.WriteLine($"Replication gate — {Environment.ProcessorCount} processors, {Jobs.Workers} job workers");

var reg = new NetMessageRegistry();
NetReplication.RegisterMessages(reg);
reg.Register<NetInputBatch<MoveInput>>(20, NetChannel.Unreliable);
reg.RegisterRaw(100, "join-state", NetChannel.ReliableOrdered);

void Section(string name, Action body)
{
    try { body(); }
    catch (Exception e) { Gate.Check(name + " (threw)", false, e.ToString()); }
}

const float Radius = 450f;
const int Budget = 64 * 1024;
float posBound = MathF.Sqrt(3) * NetQuant.MaxError(-1024, 1024, 18) + 1e-4f;   // 3-D quantization error of a position

// ── 1–4: 2 000 movers, 4 clients ──
Section("movers", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg());
    host.R.BytesPerSecondPerClient = Budget;
    const int N = 2000;
    var m = new Movers(N, 1200f, 7);
    for (int i = 0; i < N; i++) { var o = i % 4 == 0 ? Factory.Anim() : Factory.Mover(); m.Place(o, i, 0); m.Objs[i] = o; host.R.Spawn(o, i % 4 == 0 ? "anim" : "mover"); }
    var bell = Factory.Bell(); host.R.Spawn(bell, "bell");
    var bellAnim = bell.GetComponent<NetAnimState>()!;
    var spots = new[] { new Vector3(-250, 0, -250), new Vector3(250, 0, -250), new Vector3(-250, 0, 250), new Vector3(250, 0, 250), new Vector3(0, 0, 0) };
    host.S.PlayerJoined += p => { if (!p.IsLocal) { var a = Factory.Avatar(); a.Transform.Position = spots[(p.Id - 1) % spots.Length]; host.R.Spawn(a, "avatar", p, NetAuthority.Owner); } };
    var cl = new Peer[4];
    for (int k = 0; k < 4; k++) cl[k] = rig.AddClient(reg, Cfg(), host, seed: 10 + k, sim: s => s.Set(latencyMs: 50, jitterMs: 10, loss: 0.10));
    bool moving = true; double t0 = rig.T;
    rig.Game = () =>
    {
        double t = rig.T - t0;
        if (moving) for (int i = 0; i < N; i++) m.Place(m.Objs[i], i, t);
        if (moving) bellAnim.Clip.Value = (uint)(t % 256);
    };
    // join: every client gets its relevant set
    double tj = rig.T;
    bool joined = rig.Until(() => cl.All(c => c.S.IsConnected && c.R.ObjectCount > 0 && c.R.ObjectCount == RelevantCount(host, c.S.LocalPlayer!)), 20);
    double joinSecs = rig.T - tj;
    Gate.Info($"join: 4 clients spawned their relevant sets in {joinSecs:F2} s simulated ({string.Join(", ", cl.Select(c => c.R.ObjectCount))} objects of {host.R.ObjectCount}; radius {Radius} m)");

    // motion: render-time error (vs the analytic position at the client's render time) and bytes per client
    var errs = new List<double>(); var lagNow = new List<double>();
    long[] snap0 = new long[4]; double tw0 = 0;
    double buildMs = 0; int builds = 0; int parallelBuilds = 0;
    int frames = 0;
    while (rig.T - t0 < 12)
    {
        double t = rig.T - t0;
        if (frames == 0 && t >= 3) { for (int k = 0; k < 4; k++) snap0[k] = host.R.GetClientStats(k).SnapshotBytes; tw0 = rig.T; }
        rig.Step();
        if (host.R.LastBuildMs > 0) { buildMs += host.R.LastBuildMs; builds++; if (host.R.LastBuildParallel) parallelBuilds++; }
        if (t >= 3) frames++;
        if (t >= 3 && frames % 30 == 0)
            foreach (var c in cl)
            {
                double rt = c.S.HostTime - c.R.InterpolationDelay;
                foreach (var id in c.R.ClientObjects)
                {
                    var h = host.R.Find(id.NetId);
                    if (h == null || id.Kind == "avatar" || id.Kind == "bell") continue;
                    int i = m.IndexOf(h.Owner);
                    if (i < 0) continue;
                    errs.Add(Vector3.Distance(id.Owner.Transform.Position, m.At(i, rt, t0, rig, host)));
                    lagNow.Add(Vector3.Distance(id.Owner.Transform.Position, h.Owner.Transform.Position));
                }
            }
    }
    double window = rig.T - tw0;
    var rates = Enumerable.Range(0, 4).Select(k => (host.R.GetClientStats(k).SnapshotBytes - snap0[k]) / window).ToArray();
    errs.Sort(); lagNow.Sort();
    double p95 = errs.Count > 0 ? errs[(int)(errs.Count * 0.95)] : double.NaN, mean = errs.Count > 0 ? errs.Average() : double.NaN;
    var st = Enumerable.Range(0, 4).Select(k => host.R.GetClientStats(k)).ToArray();
    var wire = cl.Select(c => c.S.HostConnection!.Stats.BytesInPerSec).ToArray();
    Gate.Info($"wire bytes into each client (packets, acks, keepalives, all channels): {string.Join(", ", wire.Select(w => $"{w / 1024:F1}"))} KB/s; out of each client (acks, owned state): {string.Join(", ", cl.Select(c => $"{c.S.HostConnection!.Stats.BytesOutPerSec / 1024:F1}"))} KB/s");
    Gate.Check("snapshot bytes per client within the budget", rates.All(r => r <= Budget * 1.03),
        $"{string.Join(", ", rates.Select(r => $"{r / 1024:F1}"))} KB/s (budget {Budget / 1024} KB/s) while ~{st.Average(s => s.Relevant):F0} relevant objects move; {st.Average(s => s.SentLastTick):F0} objects/tick per client, {st.Average(s => s.Pending):F0} waiting");
    Gate.Check("interpolation error while moving (vs the host at the render time)", errs.Count > 1000 && p95 < 1.0,
        $"mean {mean * 100:F1} cm, p95 {p95 * 100:F1} cm over {errs.Count} samples (2–6 m/s circles, 100 ms delay, 10 % loss); vs the host now (incl. the delay): median {lagNow[lagNow.Count / 2] * 100:F0} cm");
    var js = host.R.SnapshotJobs;
    Gate.Info($"job site: runs {js.Runs}, parallel {js.ParallelRuns}, back-offs {js.Backoffs}, serial {js.SerialMsPerItem * 64:F3} ms/client, parallel {js.ParallelMsPerItem * 64:F3} ms/client");
    Gate.Info($"host snapshot build: {buildMs / Math.Max(1, builds):F2} ms per frame with a tick (avg over {builds}), parallel in {parallelBuilds} of them; per client: full sends {string.Join(", ", st.Select(s => s.FullSends))}, nacks {string.Join(", ", st.Select(s => s.Nacks))}");

    // stop: convergence
    moving = false;
    double ts = rig.T;
    (double Pos, double RotDeg, int Bad) worst = default;
    bool conv = rig.Until(() => { worst = Converged(host, cl, posBound); return worst.Bad == 0; }, 8);
    var anim = AnimMismatch(host, cl);
    if (worst.Bad > 0 || anim > 0) DumpBad(host, cl, posBound);
    Gate.Check("each client spawns exactly its relevant set", joined && cl.All(c => SameSet(host, c)),
        $"{string.Join(", ", st.Select(s => s.Relevant))} relevant of {host.R.ObjectCount} (2 000 movers + 1 bell + 4 avatars); after settling, every client's set equals the host's view of it");
    Gate.Check("after stopping, every client converges to the host's state", conv && anim == 0,
        $"in {rig.T - ts:F2} s simulated: worst position error {worst.Pos * 1000:F2} mm (bound {posBound * 1000:F2} mm), rotation {worst.RotDeg:F3}° (bound 0.3°), anim field mismatches {anim}; bytes/s now {string.Join(", ", Enumerable.Range(0, 4).Select(k => $"{host.R.GetClientStats(k).SnapshotBytesPerSec / 1024:F1}"))} KB/s");

    // 3. relevancy: client 0's focus jumps 900 m
    int spawns = 0, despawns = 0;
    cl[0].R.Spawned += _ => spawns++;
    cl[0].R.Despawned += _ => despawns++;
    var av0 = cl[0].R.ClientObjects.First(i => i.IsLocallyOwned);
    var before = cl[0].R.ClientObjects.Select(i => i.NetId).ToHashSet();
    av0.Owner.Transform.Position = new Vector3(400, 0, 400);
    rig.Until(() => false, 4);
    var p0 = host.S.Players.First(p => p.Id == cl[0].S.LocalPlayer!.Id);
    var focus = host.R.Find(av0.NetId)!.Owner.Transform.Position;
    int wrongIn = 0, wrongOut = 0;
    for (int i = 0; i < N; i++)
    {
        var id = m.Objs[i].GetComponent<NetIdentity>()!;
        float d = Dist2D(m.Objs[i].Transform.Position, focus);
        bool rel = host.R.IsRelevantTo(id, p0);
        if (d <= Radius && !rel) wrongOut++;
        if (d > Radius * host.R.RelevancyHysteresis && rel) wrongIn++;
    }
    var after = cl[0].R.ClientObjects.Select(i => i.NetId).ToHashSet();
    Gate.Check("relevancy: spawn and despawn by distance", SameSet(host, cl[0]) && wrongIn == 0 && wrongOut == 0 && spawns > 100 && despawns > 100,
        $"focus moved (−250,−250) → (400,400): {despawns} despawned, {spawns} spawned on the client ({before.Intersect(after).Count()} kept); host views: {wrongOut} inside the radius missing, {wrongIn} beyond radius × {host.R.RelevancyHysteresis} kept; client set = host view {SameSet(host, cl[0])}");

    // 4. join in progress: a fifth client
    double tj5 = rig.T;
    var c5 = rig.AddClient(reg, Cfg(), host, seed: 99, sim: s => s.Set(latencyMs: 50, jitterMs: 10, loss: 0.10));
    bool got5 = rig.Until(() => c5.S.IsConnected && c5.R.ObjectCount > 0 && c5.R.ObjectCount == RelevantCount(host, c5.S.LocalPlayer!) && Converged(host, new[] { c5 }, posBound).Bad == 0, 15);
    Gate.Check("join in progress: a new client gets the live set", got5 && SameSet(host, c5),
        $"client 5 (focus at the origin) has {c5.R.ObjectCount} objects = its relevant set, converged, {rig.T - tj5:F2} s after connecting");
});

// ── 2. allocation-free per frame in steady state ──
Section("allocation", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg());
    host.R.BytesPerSecondPerClient = Budget;
    var spots = new[] { new Vector3(-250, 0, -250), new Vector3(250, 0, -250), new Vector3(-250, 0, 250), new Vector3(250, 0, 250) };
    // steady state = no relevancy changes: no circle comes near a client's enter (R) or leave (R × hysteresis) distance
    bool Clear(Vector3 c) => spots.All(f => { float d = Dist2D(c, f); return d < Radius - 25 || d > Radius * 1.15f + 25; });
    const int N = 2000;
    var m = new Movers(N, 1200f, 17, accept: Clear);
    for (int i = 0; i < N; i++) { var o = i % 4 == 0 ? Factory.Anim() : Factory.Mover(); m.Place(o, i, 0); m.Objs[i] = o; host.R.Spawn(o, i % 4 == 0 ? "anim" : "mover"); }
    host.S.PlayerJoined += p => { if (!p.IsLocal) { var a = Factory.Avatar(); a.Transform.Position = spots[(p.Id - 1) % 4]; host.R.Spawn(a, "avatar", p, NetAuthority.Owner); } };
    var cl = new Peer[4];
    for (int k = 0; k < 4; k++) cl[k] = rig.AddClient(reg, Cfg(), host, seed: 60 + k, sim: s => s.Set(latencyMs: 50, jitterMs: 10, loss: 0.10));
    double t0 = rig.T;
    rig.Game = () => { double t = rig.T - t0; for (int i = 0; i < N; i++) m.Place(m.Objs[i], i, t); };
    rig.Until(() => cl.All(c => c.S.IsConnected && c.R.ObjectCount == RelevantCount(host, c.S.LocalPlayer!)), 20);
    rig.Until(() => false, 5);   // warm: pools, rings, queues at their high-water marks
    int spawns = 0, despawns = 0;
    foreach (var c in cl) { c.R.Spawned += _ => spawns++; c.R.Despawned += _ => despawns++; }
    long sent0 = Enumerable.Range(0, 4).Sum(k => host.R.GetClientStats(k).ObjectsSent);
    long a0 = GC.GetTotalAllocatedBytes(precise: true);
    for (int f = 0; f < 300; f++) rig.Step();
    long alloc = GC.GetTotalAllocatedBytes(precise: true) - a0;
    long sent = Enumerable.Range(0, 4).Sum(k => host.R.GetClientStats(k).ObjectsSent) - sent0;
    Gate.Check("allocation-free per frame in steady state", alloc < 8 * 1024 && spawns == 0 && despawns == 0 && sent > 10_000,
        $"{alloc} B over 300 frames (5 s): host + 4 clients (sessions, NetSim 10 % loss, replication, interpolation) with 2 000 objects moving; {sent} entries replicated, {spawns} spawns / {despawns} despawns in the window");
});

// ── parallel build = serial build ──
Section("parallel", () =>
{
    (long[] Bytes, long[] Sent, double Ms, int Par) Run(NetBuildMode mode)
    {
        var rig = new Rig();
        var cfg = Cfg(); cfg.MaxPlayers = 12;
        var host = rig.AddHost(reg, cfg);
        host.R.BuildMode = mode;
        host.R.BytesPerSecondPerClient = Budget;
        const int N = 2000;
        var m = new Movers(N, 1200f, 23);
        for (int i = 0; i < N; i++) { var o = Factory.Mover(); m.Place(o, i, 0); m.Objs[i] = o; host.R.Spawn(o, "mover"); }
        host.S.PlayerJoined += p => { if (!p.IsLocal) { var a = Factory.Avatar(); float ang = p.Id * 0.785f; a.Transform.Position = new Vector3(300 * MathF.Cos(ang), 0, 300 * MathF.Sin(ang)); host.R.Spawn(a, "avatar", p, NetAuthority.Owner); } };
        for (int k = 0; k < 8; k++) rig.AddClient(cfg, host, seed: 70 + k, reg: reg, sim: s => s.Set(latencyMs: 50, jitterMs: 10, loss: 0.10));
        double t0 = rig.T; double ms = 0; int builds = 0, par = 0;
        rig.Game = () => { double t = rig.T - t0; for (int i = 0; i < N; i++) m.Place(m.Objs[i], i, t); };
        while (rig.T - t0 < 6) { rig.Step(); if (host.R.LastBuildMs > 0 && rig.T - t0 > 2) { ms += host.R.LastBuildMs; builds++; if (host.R.LastBuildParallel) par++; } }
        var bytes = Enumerable.Range(0, host.R.ClientCount).Select(k => host.R.GetClientStats(k).SnapshotBytes).ToArray();
        var sent = Enumerable.Range(0, host.R.ClientCount).Select(k => host.R.GetClientStats(k).ObjectsSent).ToArray();
        return (bytes, sent, ms / Math.Max(1, builds), par);
    }
    var ser = Run(NetBuildMode.Serial);
    var pr = Run(NetBuildMode.Parallel);
    Gate.Check("parallel snapshot build = serial build", ser.Bytes.SequenceEqual(pr.Bytes) && ser.Sent.SequenceEqual(pr.Sent) && pr.Par > 0,
        $"8 clients × 2 000 objects, 6 s: identical snapshot bytes ({ser.Bytes.Sum() / 1024} KB) and entries ({ser.Sent.Sum()}) per client; build {ser.Ms:F2} ms serial, {pr.Ms:F2} ms in parallel over {Jobs.Workers} workers (shared machine; Adaptive mode picks per run)");
});

// ── 4b. the live set inside the game's own join message ──
Section("liveset", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg());
    var m = new Movers(300, 400, 3);
    for (int i = 0; i < 300; i++) { var o = Factory.Mover(); m.Place(o, i, 0); m.Objs[i] = o; host.R.Spawn(o, "mover"); }
    host.S.PlayerJoined += p =>
    {
        if (p.IsLocal) return;
        var w = NetWriter.Rent(64 * 1024);
        try { w.WriteUInt32(0xC0FFEE); host.R.WriteLiveSet(p, ref w); host.S.SendRaw(p, 100, w.WrittenSpan); }
        finally { w.Dispose(); }
    };
    var c = rig.AddClient(reg, Cfg(), host, seed: 5, sim: null);
    int atMsg = -1; uint seed = 0;
    c.S.OnRaw(100, (NetPlayer f, ref NetReader r) => { seed = r.ReadUInt32(); c.R.ReadLiveSet(ref r); atMsg = c.R.ObjectCount; });
    rig.Until(() => atMsg >= 0, 3);
    rig.Until(() => false, 1);
    int expect = RelevantCount(host, c.S.LocalPlayer!);
    Gate.Check("live set through the game's join message", atMsg == expect && expect > 50 && seed == 0xC0FFEE && SameSet(host, c) && host.R.GetClientStats(0).Spawns == expect,
        $"the join message carried {atMsg} objects (= the relevant set {expect}); no spawn was sent twice (host spawns for the client: {host.R.GetClientStats(0).Spawns})");
});

// ── 5–6: owned objects and the veto ──
Section("owned", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg());
    host.S.PlayerJoined += p => { if (!p.IsLocal) { var a = Factory.Avatar(); a.Transform.Position = new Vector3(p.Id * 10, 0, 0); host.R.Spawn(a, "avatar", p, NetAuthority.Owner); } };
    var a1 = rig.AddClient(reg, Cfg(), host, seed: 21, sim: s => s.Set(latencyMs: 50, jitterMs: 10, loss: 0.10));
    var a2 = rig.AddClient(reg, Cfg(), host, seed: 22, sim: s => s.Set(latencyMs: 50, jitterMs: 10, loss: 0.10));
    rig.Until(() => a1.R.ObjectCount == 2 && a2.R.ObjectCount == 2, 6);
    var mine = a1.R.ClientObjects.First(i => i.IsLocallyOwned);
    var onHost = host.R.Find(mine.NetId)!;
    var onOther = a2.R.Find(mine.NetId)!;
    // move 5 m/s along x for 2 s
    bool walking = true;
    Vector3 start = mine.Owner.Transform.Position;
    double tw = rig.T; double maxLag = 0;
    rig.Game = () => { if (walking) mine.Owner.Transform.Position = start + new Vector3((float)(rig.T - tw) * 5f, 0, 0); };
    while (rig.T - tw < 2) { rig.Step(); maxLag = Math.Max(maxLag, Vector3.Distance(onOther.Owner.Transform.Position, mine.Owner.Transform.Position)); }
    walking = false;
    rig.Until(() => false, 1.5);
    var pc = mine.Owner.Transform.Position; var ph = onHost.Owner.Transform.Position; var po = onOther.Owner.Transform.Position;
    Gate.Check("owned object flows client → host → others", Vector3.Distance(pc, ph) <= posBound && Vector3.Distance(ph, po) <= posBound && Vector3.Distance(pc, start) > 9.9f,
        $"walked {Vector3.Distance(pc, start):F2} m: host copy {Vector3.Distance(pc, ph) * 1000:F2} mm away, the other client's {Vector3.Distance(ph, po) * 1000:F2} mm from the host's (bound {posBound * 1000:F2} mm); the other client trailed by ≤ {maxLag:F2} m while it walked (interpolation delay + RTT)");

    // veto: a teleport
    host.R.ValidateOwned = (in NetOwnedUpdate u) => Vector3.Distance(u.CurrentPosition, u.ProposedPosition) <= 12f * (float)u.Dt + 1.5f;
    int vetoed = 0, corrected = 0;
    host.R.Vetoed += (_, _) => vetoed++;
    a1.R.Corrected += _ => corrected++;
    var hostBefore = onHost.Owner.Transform.Position;
    double maxHostJump = 0, maxOtherJump = 0;
    mine.Owner.Transform.Position += new Vector3(200, 0, 0);
    double tv = rig.T;
    while (rig.T - tv < 2)
    {
        rig.Step();
        maxHostJump = Math.Max(maxHostJump, Vector3.Distance(onHost.Owner.Transform.Position, hostBefore));
        maxOtherJump = Math.Max(maxOtherJump, Vector3.Distance(onOther.Owner.Transform.Position, hostBefore));
    }
    var back = Vector3.Distance(mine.Owner.Transform.Position, onHost.Owner.Transform.Position);
    Gate.Check("veto hook: a teleport is refused and the owner corrected", vetoed > 0 && corrected > 0 && back <= posBound && maxHostJump < 0.5 && maxOtherJump < 0.5,
        $"{vetoed} proposals vetoed, {corrected} correction(s) applied; the owner is back {back * 1000:F2} mm from the host's copy; the host copy moved ≤ {maxHostJump:F3} m, the other client's ≤ {maxOtherJump:F3} m");
});

// ── 6b. hand-over: SetOwner carries the state as written at the hand-over (MALLEUS: a demon goes over to the game of the
// priest it hunts — the host writes its last word and hands it over in the same frame), and back ──
Section("handover", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg());
    var c = rig.AddClient(reg, Cfg(), host, seed: 41, sim: s => s.Set(latencyMs: 40, jitterMs: 5, loss: 0.05));
    var a = Factory.Avatar(); a.Transform.Position = new Vector3(10, 0, 10);
    var id = host.R.Spawn(a, "avatar");
    rig.Until(() => c.R.ObjectCount == 1, 4);
    rig.Until(() => false, 0.5);
    var said = new Vector3(60, 0, -40); a.Transform.Position = said;   // (no tick between this and the hand-over)
    host.R.SetOwner(id, host.S.Players.First(p => !p.IsLocal), NetAuthority.Owner);
    NetIdentity? got = null; rig.Until(() => (got = c.R.ClientObjects.FirstOrDefault(i => i.IsLocallyOwned)) != null, 4);
    var at = got?.Owner.Transform.Position ?? new Vector3(float.NaN);
    var moved = new Vector3(80, 0, -20);
    if (got != null) got.Owner.Transform.Position = moved;
    rig.Until(() => Vector3.Distance(a.Transform.Position, moved) <= posBound, 3);
    var hostHad = a.Transform.Position;
    host.R.SetOwner(id, null, NetAuthority.Host);
    NetIdentity? shown = null; rig.Until(() => (shown = c.R.ClientObjects.FirstOrDefault(i => !i.IsLocallyOwned)) != null, 4);
    rig.Until(() => false, 0.5);
    var back = shown?.Owner.Transform.Position ?? new Vector3(float.NaN);
    Gate.Check("hand-over: the new owner starts from the host's last word, and back", Vector3.Distance(at, said) <= posBound && Vector3.Distance(hostHad, moved) <= posBound && Vector3.Distance(back, moved) <= posBound,
        $"written in the hand-over's frame ({said}): the new owner began {Vector3.Distance(at, said) * 1000:F2} mm from it; its move reached the host {Vector3.Distance(hostHad, moved) * 1000:F2} mm off; taken back, the client's copy {Vector3.Distance(back, moved) * 1000:F2} mm from the owner's last word");
});

// ── 7. prediction ──
Section("prediction", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg());
    var hostIn = new NetInputStream<MoveInput>(host.S);
    hostIn.Bind(host.R);
    NetIdentity? hostObj = null;
    hostIn.Process = (NetPlayer p, uint seq, ref MoveInput mi) => { if (hostObj != null) hostObj.Owner.Transform.Position += new Vector3(mi.X, 0, mi.Z) * 4f * mi.Dt; };
    host.S.PlayerJoined += p => { if (!p.IsLocal) { var a = Factory.Avatar(); hostObj = host.R.Spawn(a, "pmover", p, NetAuthority.Host, predicted: true); } };
    var c = rig.AddClient(reg, Cfg(), host, seed: 31, sim: s => s.Set(latencyMs: 50, jitterMs: 10, loss: 0.10));
    var cin = new NetInputStream<MoveInput>(c.S);
    cin.Bind(c.R);
    int reconciles = 0; double maxCorrection = 0;
    c.R.Reconcile = (obj, words, ack) =>
    {
        reconciles++;
        var ts = obj.TransformState!;
        var p = ts.DecodePosition(words.Slice(obj.OffsetOf(ts), ts.Layout.Count));
        for (int i = 0; i < cin.PendingCount; i++) { var mi = cin.Pending(i); p += new Vector3(mi.X, 0, mi.Z) * 4f * mi.Dt; }
        maxCorrection = Math.Max(maxCorrection, Vector3.Distance(p, obj.Owner.Transform.Position));
        obj.Owner.Transform.Position = p;
    };
    rig.Until(() => c.R.ObjectCount == 1, 5);
    var mine = c.R.ClientObjects.First();
    bool driving = true; int pushed = 0; uint lastSeq = 0;
    rig.Game = () =>
    {
        if (!driving) return;
        float a = pushed * 0.01f;
        var mi = new MoveInput { X = MathF.Cos(a), Z = MathF.Sin(a), Dt = 1 / 60f };
        lastSeq = cin.Push(in mi); pushed++;
        mine.Owner.Transform.Position += new Vector3(mi.X, 0, mi.Z) * 4f * mi.Dt;   // predict
    };
    rig.Until(() => false, 3);
    driving = false;
    rig.Until(() => c.R.LastInputAck == lastSeq, 3);
    rig.Until(() => false, 0.5);
    double err = Vector3.Distance(mine.Owner.Transform.Position, hostObj!.Owner.Transform.Position);
    Gate.Check("prediction: inputs echoed, client reconciles to the host", c.R.LastInputAck == lastSeq && err <= posBound && reconciles > 10 && maxCorrection < 0.05,
        $"{pushed} inputs (10 % loss, 3 per packet), last acknowledged {c.R.LastInputAck}/{lastSeq}; {reconciles} reconciles, largest correction {maxCorrection * 1000:F1} mm; final error {err * 1000:F2} mm (bound {posBound * 1000:F2})");
});

// ── 8. the Steam shape: a message transport ──
Section("message-transport", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg(), message: true);
    host.R.BytesPerSecondPerClient = Budget;
    const int N = 500;
    var m = new Movers(N, 900, 11);
    for (int i = 0; i < N; i++) { var o = Factory.Mover(); m.Place(o, i, 0); m.Objs[i] = o; host.R.Spawn(o, "mover"); }
    host.S.PlayerJoined += p => { if (!p.IsLocal) { var a = Factory.Avatar(); a.Transform.Position = new Vector3(p.Id == 1 ? -200 : 200, 0, 0); host.R.Spawn(a, "avatar", p, NetAuthority.Owner); } };
    var c1 = rig.AddClient(reg, Cfg(), host, seed: 41, sim: null, message: true);
    var c2 = rig.AddClient(reg, Cfg(), host, seed: 42, sim: null, message: true);
    bool moving = true; double t0 = rig.T;
    rig.Game = () => { if (moving) for (int i = 0; i < N; i++) m.Place(m.Objs[i], i, rig.T - t0); };
    rig.Until(() => c1.R.ObjectCount > 0 && c2.R.ObjectCount > 0, 5);
    rig.Until(() => false, 4);
    moving = false;
    (double Pos, double RotDeg, int Bad) worst = default;
    bool conv = rig.Until(() => { worst = Converged(host, new[] { c1, c2 }, posBound); return worst.Bad == 0; }, 6);
    var mine = c1.R.ClientObjects.First(i => i.IsLocallyOwned);
    mine.Owner.Transform.Position += new Vector3(3, 0, 0);
    rig.Until(() => false, 1.5);
    var other = c2.R.Find(mine.NetId)!;
    double owned = Vector3.Distance(other.Owner.Transform.Position, mine.Owner.Transform.Position);
    var s1 = host.R.GetClientStats(0);
    Gate.Check("replication over a message transport (explicit acks)", conv && SameSet(host, c1) && SameSet(host, c2) && owned <= posBound && s1.FullSends < s1.ObjectsSent / 5,
        $"{c1.R.ObjectCount} + {c2.R.ObjectCount} objects, converged (worst {worst.Pos * 1000:F2} mm); owned avatar seen by the other client {owned * 1000:F2} mm off; client 1: {s1.ObjectsSent} entries sent, {s1.FullSends} full (baselines advance through explicit acks)");
});

// ── 9. engine wiring and the dev tab ──
Section("engine", () =>
{
    var rig = new Rig();
    var host = rig.AddHost(reg, Cfg());
    var c = rig.AddClient(reg, Cfg(), host, seed: 51, sim: s => s.Set(latencyMs: 20));
    rig.Peers.Clear();   // the engine drives them now
    host.R.AttachToEngine(); c.R.AttachToEngine();
    int ends = 0; host.S.EndOfFrame += () => ends++;
    var begin = typeof(Engine).GetMethod("RaiseFrameBegin", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var end = typeof(Engine).GetMethod("RaiseFrameEnd", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var obj = Factory.Mover(); host.R.Spawn(obj, "mover");
    for (int f = 0; f < 120 && c.R.ObjectCount == 0; f++) { rig.T += 1 / 60.0; begin.Invoke(null, null); end.Invoke(null, null); }
    bool driven = c.S.IsConnected && c.R.ObjectCount == 1 && ends > 0 && host.S.IsAttachedToEngine;
    host.R.DetachFromEngine(); host.S.DetachFromEngine(); c.R.DetachFromEngine(); c.S.DetachFromEngine();
    int endsAfter = ends; begin.Invoke(null, null); end.Invoke(null, null);
    Gate.Check("engine wiring: FrameBegin / FrameEnd drive attached sessions and replication", driven && ends == endsAfter,
        $"joined and replicated through the engine hooks alone ({ends} frame ends); detached: no more calls");

    var sink = new RecordingSink();
    NetDebugTab.Build(sink, () => host.S, () => host.R);
    var hostText = sink.Eval();
    var csink = new RecordingSink();
    NetDebugTab.Build(csink, () => c.S, () => c.R);
    var cliText = csink.Eval();
    csink.SetSlider("latency ms", 120);
    var panel = NetDebugTab.CreatePanel(() => host.S, () => host.R);
    var sim = (NetSim)c.S.Transport;
    Gate.Check("Net dev tab (role, peers, replication, NetSim sliders)", hostText.Contains("Host") && hostText.Contains("rtt") && hostText.Contains("relevant") && cliText.Contains("Client")
        && sim.LatencyMs == 120 && panel.Widgets.Count >= 12 && sink.Sliders == 5,
        $"{sink.Rows} rows, {sink.Sliders} sliders; the latency slider set the client's NetSim to {sim.LatencyMs} ms; ImGui panel with {panel.Widgets.Count} widgets. Host tab:\n      " + hostText.Replace("\n", "\n      "));
});

return Gate.Report("Replication gate: all checks passed", "Replication gate FAILED");

// ── helpers ──

static NetConfig Cfg() => new() { GameId = "repl-gate", GameVersion = "1", MaxPlayers = 8 };

static float Dist2D(Vector3 a, Vector3 b) { float dx = a.X - b.X, dz = a.Z - b.Z; return MathF.Sqrt(dx * dx + dz * dz); }

static int RelevantCount(Peer host, NetPlayer clientLocal)
{
    var p = host.S.Players.FirstOrDefault(x => x.Id == clientLocal.Id);
    if (p == null) return -1;
    int n = 0;
    foreach (var id in host.Spawned) if (id.IsSpawned && host.R.IsRelevantTo(id, p)) n++;
    return n;
}

static bool SameSet(Peer host, Peer c)
{
    var p = host.S.Players.FirstOrDefault(x => x.Id == c.S.LocalPlayer!.Id);
    if (p == null) return false;
    var want = host.Spawned.Where(id => id.IsSpawned && host.R.IsRelevantTo(id, p)).Select(id => id.NetId).ToHashSet();
    var have = c.R.ClientObjects.Select(id => id.NetId).ToHashSet();
    return want.SetEquals(have);
}

static (double Pos, double RotDeg, int Bad) Converged(Peer host, IEnumerable<Peer> clients, float bound)
{
    double wp = 0, wr = 0; int bad = 0;
    foreach (var c in clients)
        foreach (var id in c.R.ClientObjects)
        {
            if (id.IsLocallyOwned || id.TransformState == null) continue;
            var h = host.R.Find(id.NetId);
            if (h == null) { bad++; continue; }
            var a = id.Owner.Transform; var b = h.Owner.Transform;
            double dp = Vector3.Distance(a.Position, b.Position);
            double dot = Math.Abs(Quaternion.Dot(a.UseOrientation ? a.Orientation : Quaternion.Identity, b.UseOrientation ? b.Orientation : Quaternion.Identity));
            double dr = 2 * Math.Acos(Math.Min(1, dot)) * 180 / Math.PI;
            wp = Math.Max(wp, dp); wr = Math.Max(wr, dr);
            if (dp > bound || dr > 0.3) bad++;
        }
    return (wp, wr, bad);
}

static void DumpBad(Peer host, IEnumerable<Peer> clients, float bound)
{
    int shown = 0;
    foreach (var c in clients)
        foreach (var id in c.R.ClientObjects)
        {
            if (id.IsLocallyOwned || id.TransformState == null) continue;
            var h = host.R.Find(id.NetId);
            if (h == null) continue;
            double dp = Vector3.Distance(id.Owner.Transform.Position, h.Owner.Transform.Position);
            var a = id.Owner.GetComponent<NetAnimState>(); var ha = h.Owner.GetComponent<NetAnimState>();
            bool am = a != null && ha != null && (a.Clip.Value != ha.Clip.Value || a.Flags.Value != ha.Flags.Value || MathF.Abs(a.Phase.Value - ha.Phase.Value) > 0.5f / 255 + 1e-4f);
            if (dp <= bound && !am) continue;
            if (shown++ >= 6) return;
            var p = host.S.Players.First(x => x.Id == c.S.LocalPlayer!.Id);
            Console.WriteLine($"    BAD #{id.NetId} {id.Kind} on {p.Name}: err {dp * 1000:F2} mm anim {am} host {h.Owner.Transform.Position}\n      host view: {host.R.DescribeView(p, id.NetId)}\n      client: {c.R.DescribeObject(id.NetId)}");
        }
}

static int AnimMismatch(Peer host, IEnumerable<Peer> clients)
{
    int bad = 0;
    foreach (var c in clients)
        foreach (var id in c.R.ClientObjects)
        {
            var a = id.Owner.GetComponent<NetAnimState>();
            if (a == null) continue;
            var h = host.R.Find(id.NetId)?.Owner.GetComponent<NetAnimState>();
            if (h == null) { bad++; continue; }
            if (a.Clip.Value != h.Clip.Value || a.Flags.Value != h.Flags.Value || MathF.Abs(a.Phase.Value - h.Phase.Value) > 0.5f / 255 + 1e-4f) bad++;
        }
    return bad;
}

// ── types ──

struct MoveInput : INetMessage
{
    public float X, Z, Dt;
    public void Write(ref NetWriter w) { w.WriteFloat(X); w.WriteFloat(Z); w.WriteFloat(Dt); }
    public void Read(ref NetReader r) { X = r.ReadFloat(); Z = r.ReadFloat(); Dt = r.ReadFloat(); }
}

static class Factory
{
    static int _id = 1;
    public static SimObject Mover()
    {
        var o = new SimObject(_id++, "mover");
        o.AddComponent(new NetTransformState(1024, 18, NetTransformState.RotationMode.Full, velocity: true));
        return o;
    }
    public static SimObject Anim()
    {
        var o = Mover();
        o.AddComponent(new NetAnimState());
        return o;
    }
    public static SimObject Avatar()
    {
        var o = new SimObject(_id++, "avatar");
        o.AddComponent(new NetTransformState(1024, 18, NetTransformState.RotationMode.Yaw, velocity: true));
        return o;
    }
    public static SimObject Bell()
    {
        var o = new SimObject(_id++, "bell");
        o.AddComponent(new NetAnimState());
        return o;
    }
    public static void Kinds(NetReplication r)
    {
        r.RegisterKind("mover", (in NetSpawnInfo i) => Mover(), radius: 450f);
        r.RegisterKind("anim", (in NetSpawnInfo i) => Anim(), radius: 450f);
        r.RegisterKind("avatar", (in NetSpawnInfo i) => Avatar(), alwaysRelevant: true, priority: 4);
        r.RegisterKind("pmover", (in NetSpawnInfo i) => Avatar(), alwaysRelevant: true, priority: 4);
        r.RegisterKind("bell", (in NetSpawnInfo i) => Bell(), alwaysRelevant: true);
    }
}

/// <summary>Objects on circles: centre, radius 5–20 m, 2–6 m/s, facing along the path; a quarter animate.</summary>
sealed class Movers
{
    public readonly SimObject[] Objs;
    readonly Vector3[] _c; readonly float[] _r, _w, _ph;
    readonly Dictionary<SimObject, int> _index = new();
    readonly NetAnimState?[] _anim;
    static readonly NetAnimState NoAnim = new();
    public Movers(int n, float area, int seed, Func<Vector3, bool>? accept = null)
    {
        Objs = new SimObject[n]; _anim = new NetAnimState?[n]; _c = new Vector3[n]; _r = new float[n]; _w = new float[n]; _ph = new float[n];
        var rng = new Random(seed);
        for (int i = 0; i < n; i++)
        {
            do _c[i] = new Vector3((float)(rng.NextDouble() - 0.5) * area, (float)rng.NextDouble() * 4, (float)(rng.NextDouble() - 0.5) * area);
            while (accept != null && !accept(_c[i]));
            _r[i] = 5 + (float)rng.NextDouble() * 15;
            float speed = 2 + (float)rng.NextDouble() * 4;
            _w[i] = speed / _r[i] * (rng.Next(2) == 0 ? 1 : -1);
            _ph[i] = (float)(rng.NextDouble() * Math.Tau);
        }
    }
    public int IndexOf(SimObject o) => _index.TryGetValue(o, out int i) ? i : -1;
    public void Place(SimObject o, int i, double t)
    {
        if (_anim[i] == null) _index[o] = i;
        float a = _ph[i] + _w[i] * (float)t;
        var tf = o.Transform;
        tf.Position = _c[i] + new Vector3(_r[i] * MathF.Cos(a), 0, _r[i] * MathF.Sin(a));
        tf.Orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -a);
        tf.UseOrientation = true;
        var anim = _anim[i] ??= o.GetComponent<NetAnimState>() ?? NoAnim;
        if (anim != NoAnim) { anim.Clip.Value = (uint)(i % 7); anim.Phase.Value = (float)((t * 0.5 + i * 0.01) % 1.0); anim.Speed.Value = 1.5f; anim.Flags.Value = (uint)(i & 0xFF); }
    }
    /// <summary>Where object i was at host time <paramref name="hostTime"/> (the motion started at rig time t0 = host time t0h).</summary>
    public Vector3 At(int i, double hostTime, double t0, Rig rig, Peer host)
    {
        double t = hostTime - (host.S.HostTime - (rig.T - t0));
        float a = _ph[i] + _w[i] * (float)Math.Max(0, t);
        return _c[i] + new Vector3(_r[i] * MathF.Cos(a), 0, _r[i] * MathF.Sin(a));
    }
}

sealed class Peer
{
    public NetSession S = null!;
    public NetReplication R = null!;
    public SimObject Root = new(0, "root");
    public NetSim? Sim;
    public readonly List<NetIdentity> Spawned = new();
}

/// <summary>Peers on one in-process network, on simulated time, in the engine's frame order.</summary>
sealed class Rig
{
    public double T = 1000;
    public readonly LoopbackNetwork Net = new();
    public readonly List<Peer> Peers = new();
    public Action? Game;
    INetTransport? _hostTransport;

    public Peer AddHost(NetMessageRegistry reg, NetConfig cfg, bool message = false)
    {
        INetTransport t = message ? Net.CreateMessageEndpoint(16 * 1024) : Net.CreateEndpoint();
        _hostTransport = t;
        var p = new Peer();
        p.S = new NetSession(t, reg, cfg) { Clock = () => T };
        p.R = new NetReplication(p.S) { SpawnRoot = p.Root };
        Factory.Kinds(p.R);
        p.R.Spawned += id => p.Spawned.Add(id);
        p.S.StartHost("host");
        Peers.Add(p);
        return p;
    }

    public Peer AddClient(NetConfig cfg, Peer host, int seed, NetMessageRegistry reg, Action<NetSim>? sim) => AddClient(reg, cfg, host, seed, sim);

    public Peer AddClient(NetMessageRegistry reg, NetConfig cfg, Peer host, int seed, Action<NetSim>? sim, bool message = false)
    {
        var p = new Peer();
        INetTransport t;
        if (message) t = Net.CreateMessageEndpoint(16 * 1024);
        else
        {
            var raw = Net.CreateEndpoint();
            if (sim != null) { p.Sim = new NetSim(raw, seed) { Clock = () => T }; sim(p.Sim); t = p.Sim; }
            else t = raw;
        }
        p.S = new NetSession(t, reg, cfg) { Clock = () => T };
        p.R = new NetReplication(p.S) { SpawnRoot = p.Root };
        Factory.Kinds(p.R);
        p.S.Connect(_hostTransport!.LocalAddress, "client" + Peers.Count);
        Peers.Add(p);
        return p;
    }

    public void Step()
    {
        T += 1.0 / 60;
        for (int i = 0; i < Peers.Count; i++) Peers[i].S.Update();
        Game?.Invoke();
        for (int i = 0; i < Peers.Count; i++) Peers[i].R.Update();
        for (int i = 0; i < Peers.Count; i++) Peers[i].S.Flush();
    }

    public bool Until(Func<bool> done, double seconds)
    {
        double end = T + seconds;
        while (T < end) { Step(); if (done()) return true; }
        return done();
    }
}

sealed class RecordingSink : INetDebugSink
{
    readonly List<(string Label, Func<string> Text)> _lives = new();
    readonly Dictionary<string, Action<float>> _sliders = new();
    public int Rows => _lives.Count;
    public int Sliders => _sliders.Count;
    public void Heading(string text) => _lives.Add(("# " + text, () => ""));
    public void Live(string label, Func<string> text) => _lives.Add((label, text));
    public void Slider(string label, float min, float max, Func<float> get, Action<float> set) => _sliders[label] = set;
    public void Button(string label, Action onClick) { }
    public void SetSlider(string label, float v) => _sliders[label](v);
    public string Eval() => string.Join("\n", _lives.Select(l => l.Label.StartsWith("# ") ? l.Label : $"{l.Label}: {l.Text()}"));
}
