#:project GateKit/GateKit.csproj
#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// [net] Net gate (docs/native/net.md): the engine's networking core below replication — codec, transports, channels and
// reliability, connections and session.
//
//   dotnet run -c Release tools/check_net.cs        (CPU + localhost sockets; ~15 s)
//
// Most checks run two (or more) sessions in this process over the in-process loopback, through NetSim, on SIMULATED time
// (60 frames per simulated second, deterministic seeds): fast and repeatable. The UDP, LAN discovery and UDP allocation
// checks use real sockets on 127.0.0.1 and real time.
//
// Checks:
//   1. codec: round-trips of every type (edge varints, bits, floats, strings, spans); quantization error within its bound
//      (floats, Vector3, smallest-three quaternions); truncated and random input never throws (the reader fails);
//   2. ReliableOrdered over NetSim (20 % loss, 10 % duplication, 10 % reordering, 40 ± 25 ms): 2 000 messages each way
//      (every 7th fragmented, 3–9 KB) arrive exactly once, in order, intact;
//   3. ReliableUnordered under the same link: exactly once, intact (and really out of order);
//   4. UnreliableSequenced never delivers an older message after a newer one;
//   5. a 2 MB message fragmented and reassembled under 10 % loss (and 4 MB on a clean link), within the bandwidth cap;
//   6. handshake refusals: wrong protocol hash, wrong password (and none), full server, wrong game, wrong version,
//      ApproveJoin; the right password joins;
//   7. timeouts and disconnects: link dies → both sides time out; leave; kick; host close; handshake timeout; a restarted
//      client on the same address replaces its old connection;
//   8. zero allocation per message on the send and receive hot paths (loopback, 2 × 10 000 messages on all four channels);
//   9. a real UDP session on localhost (two sockets): join, RTT, clock sync error, 1 MB, and the UDP hot path's allocation;
//  10. LAN discovery on localhost: the host answers, the client lists it (name, players, port) and joins through it;
//  11. a message transport (reliable itself, the shape of a platform socket transport): the channel layer is bypassed —
//      join, refusal, 1 MB split over 16 KB messages, order, leave;
//  12. fuzz: 30 000 garbage and mutated datagrams at a host and a client never throw; they are dropped and counted.
using System.Diagnostics;
using System.Net;
using System.Numerics;
using BdvEngine.Net;
using GateKit;

Console.WriteLine($"Net gate — BdvEngine.Net (engine net version {NetSession.EngineNetVersion}), {Environment.ProcessorCount} processors");

var reg = new NetMessageRegistry()
    .Register<SeqMsg>(1, NetChannel.ReliableOrdered)
    .Register<BlobMsg>(2, NetChannel.ReliableOrdered)
    .Register<MoveMsg>(3, NetChannel.Unreliable);

static NetConfig Cfg() => new() { GameId = "malleus-gate", GameVersion = "1.0", SessionName = "Gate abbey", MaxPlayers = 4 };

void Section(string name, Action body)
{
    try { body(); }
    catch (Exception e) { Gate.Check(name + " (threw)", false, e.ToString()); }
}

// ── 1. codec ──
Section("codec", () =>
{
    var buf = new byte[4096];
    var w = new NetWriter(buf);
    WriteAll(ref w);
    var data = w.WrittenSpan.ToArray();
    var r = new NetReader(data);
    string why = ReadAll(ref r);
    Gate.Check("codec round-trip (all types)", why == "" && !r.Failed && r.IsAtEnd, why == "" ? $"{data.Length} B: varints 0…2⁶⁴−1, zigzag, bits, fixed ints, floats (NaN, −∞), UTF-8 (null, empty, ✝ 🜏), spans" : why);
    Gate.Check("varint sizes", NetWriter.VarUIntSize(127) == 1 && NetWriter.VarUIntSize(128) == 2 && NetWriter.VarUIntSize(16383) == 2
        && NetWriter.VarUIntSize(16384) == 3 && NetWriter.VarUIntSize(ulong.MaxValue) == 10, "127 → 1 B, 128 → 2 B, 16 384 → 3 B, 2⁶⁴−1 → 10 B");

    // growable pooled writer
    var g = NetWriter.Rent(16);
    try { for (int i = 0; i < 10_000; i++) g.WriteVarUInt((ulong)i * 977); var gr = new NetReader(g.WrittenSpan); bool ok = true; for (int i = 0; i < 10_000; i++) ok &= gr.ReadVarUInt() == (ulong)i * 977; Gate.Check("pooled writer grows", ok && !gr.Failed && g.Length > 16, $"{g.Length} B from a 16 B start"); }
    finally { g.Dispose(); }

    // fixed writer overflow
    Span<byte> small = stackalloc byte[8];
    var fw = new NetWriter(small);
    fw.WriteUInt32(1); fw.WriteUInt64(2); fw.WriteByte(3);
    Gate.Check("fixed writer overflow is flagged, not thrown", fw.Overflowed && fw.Length == 4, $"overflowed {fw.Overflowed}, kept {fw.Length} B");

    // quantization bounds
    var rng = new Random(11);
    string qd = ""; bool qok = true;
    foreach (int bits in new[] { 4, 8, 10, 12, 16, 20, 24 })
    {
        const float min = -100, max = 300;
        float ulp = MathF.BitIncrement(300f) - 300f;                 // float rounding at |v| ≤ 300 (3e-5)
        float bound = NetQuant.MaxError(min, max, bits) + ulp;
        float worst = 0;
        var vals = new float[2000];
        var qb = new byte[2000 * 4];
        for (int round = 0; round < 10; round++)
        {
            var qw = new NetWriter(qb);
            for (int i = 0; i < vals.Length; i++) { vals[i] = min + (float)rng.NextDouble() * (max - min); qw.WriteQuantized(vals[i], min, max, bits); }
            var qr = new NetReader(qw.WrittenSpan);
            for (int i = 0; i < vals.Length; i++) worst = MathF.Max(worst, MathF.Abs(qr.ReadQuantized(min, max, bits) - vals[i]));
            if (qr.Failed) qok = false;
        }
        qok &= worst <= bound;
        qd += $"{bits}b {worst:G3}≤{bound:G3}  ";
    }
    // clamping and NaN
    {
        var cw = new NetWriter(buf);
        cw.WriteQuantized(-1e9f, 0, 10, 8); cw.WriteQuantized(1e9f, 0, 10, 8); cw.WriteQuantized(float.NaN, 0, 10, 8);
        var cr = new NetReader(cw.WrittenSpan);
        qok &= cr.ReadQuantized(0, 10, 8) == 0 && cr.ReadQuantized(0, 10, 8) == 10 && cr.ReadQuantized(0, 10, 8) == 0;
    }
    Gate.Check("quantized floats within the error bound", qok, qd.Trim() + " (bound = half a step + 1 float ulp at 300; range −100…300; outside clamps, NaN → min)");

    // Vector3
    {
        float worst = 0; int n = 20_000;
        var vb = new byte[n * 8];
        var vw = new NetWriter(vb);
        var vs = new Vector3[n];
        for (int i = 0; i < n; i++) { vs[i] = new Vector3((float)rng.NextDouble() * 1024 - 512, (float)rng.NextDouble() * 64 - 8, (float)rng.NextDouble() * 1024 - 512); vw.WriteVector3(vs[i], new Vector3(-512, -8, -512), new Vector3(512, 56, 512), 18); }
        int bytes = vw.Length;
        var vr = new NetReader(vw.WrittenSpan);
        for (int i = 0; i < n; i++) { var d = vr.ReadVector3(new Vector3(-512, -8, -512), new Vector3(512, 56, 512), 18) - vs[i]; worst = MathF.Max(worst, MathF.Max(MathF.Abs(d.X), MathF.Max(MathF.Abs(d.Y), MathF.Abs(d.Z)))); }
        float bound = NetQuant.MaxError(-512, 512, 18) + 1e-4f;
        Gate.Check("Vector3 quantized within the bound", worst <= bound && !vr.Failed, $"18 bits/axis over 1 024 m: worst {worst * 1000:F3} mm ≤ {NetQuant.MaxError(-512, 512, 18) * 1000:F3} mm; {bytes / (double)n:F2} B each (bit-packed)");
    }

    // quaternions (smallest-three)
    {
        int n = 100_000;
        double worst10 = 0, worst16 = 0, sum10 = 0;
        var qb2 = new byte[n * 8];
        var qs = new Quaternion[n];
        var qw = new NetWriter(qb2);
        for (int i = 0; i < n; i++) { qs[i] = RandomRotation(rng); if ((i & 1) == 1) qs[i] = -qs[i]; qw.WriteQuaternion(qs[i]); }
        int bytes = qw.Length;
        var qr = new NetReader(qw.WrittenSpan);
        for (int i = 0; i < n; i++) { double a = AngleDeg(qs[i], qr.ReadQuaternion()); worst10 = Math.Max(worst10, a); sum10 += a; }
        for (int i = 0; i < n; i++) { var p = NetQuant.PackQuaternion(qs[i], 16); worst16 = Math.Max(worst16, AngleDeg(qs[i], NetQuant.UnpackQuaternion(p, 16))); }
        Gate.Check("quaternion smallest-three (32 bits) error", worst10 < 0.3 && !qr.Failed && bytes == n * 4,
            $"100 000 random rotations (half negated): worst {worst10:F3}°, mean {sum10 / n:F3}° at 32 bits ({bytes / (double)n:F0} B); 16 bits/component (50 bits): worst {worst16:F5}°");
    }

    // truncated and random input never throws
    {
        int threw = 0, notFailed = 0;
        for (int len = 0; len < data.Length; len++)
        {
            try { var tr = new NetReader(data.AsSpan(0, len)); ReadAll(ref tr); if (!tr.Failed) notFailed++; }
            catch { threw++; }
        }
        var junk = new byte[256];
        for (int k = 0; k < 20_000; k++)
        {
            rng.NextBytes(junk);
            int len = rng.Next(junk.Length);
            try { var jr = new NetReader(junk.AsSpan(0, len)); ReadAll(ref jr); var m = new SeqMsg(); m.Read(ref jr); var b = new BlobMsg(); b.Read(ref jr); }
            catch { threw++; }
        }
        Gate.Check("malformed input never throws", threw == 0 && notFailed == 0, $"{data.Length} truncations (all flagged Failed: {notFailed == 0}) + 20 000 random buffers: {threw} exceptions");
    }
});

// ── 2. ReliableOrdered over a bad link ──
Section("reliable-ordered", () =>
{
    var (rig, host, client, sim) = MakePair(reg, Cfg(), seed: 2);
    sim.Set(latencyMs: 40, jitterMs: 25, loss: 0.20, duplicate: 0.10, reorder: 0.10);
    bool joined = rig.Until(() => client.IsConnected, 20);
    const int N = 2000;
    int hGot = 0, hOrder = 0, hBad = 0, hNext = 0, cGot = 0, cOrder = 0, cBad = 0, cNext = 0, frags = 0;
    host.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => { hGot++; if (m.Index != hNext) hOrder++; hNext = m.Index + 1; if (!m.ContentOk) hBad++; });
    client.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => { cGot++; if (m.Index != cNext) cOrder++; cNext = m.Index + 1; if (!m.ContentOk) cBad++; });
    var cp = host.Players.FirstOrDefault(p => !p.IsLocal);
    double t0 = rig.T; int sent = 0;
    while (joined && rig.T - t0 < 120 && (hGot < N || cGot < N))
    {
        for (int k = 0; k < 25 && sent < N; k++, sent++)
        {
            var m = SeqMsg.Make(sent);
            if (m.Size > 1200) frags++;
            client.SendToHost(in m);
            host.Send(cp!, in m);
        }
        rig.Step();
    }
    var cs = client.HostConnection!.Stats; var hs = cp!.Connection!.Stats;
    Gate.Check("ReliableOrdered: exactly once, in order (20 % loss, 10 % dup, 10 % reorder)",
        joined && hGot == N && cGot == N && hOrder + cOrder == 0 && hBad + cBad == 0,
        $"joined through the bad link {joined}; {N} messages each way ({frags} fragmented, 3–9 KB): host got {hGot}, client got {cGot}, out of order/duplicate {hOrder + cOrder}, corrupt {hBad + cBad}; {rig.T - t0:F1} s simulated");
    Gate.Info($"sim: {sim.Passed} datagrams through it, lost {sim.Lost} ({sim.Lost * 100.0 / Math.Max(1, sim.Passed):F0} %), duplicated {sim.Duplicated}, held back {sim.Reordered}; resends client→host {cs.Resends}, host→client {hs.Resends}; packets lost/acked as the client measured: {cs.PacketsLost}/{cs.PacketsAcked}");
    Gate.Info($"client link: rtt {cs.RttMs:F0} ms ±{cs.JitterMs:F0} (true ≈ 2×(40 + 12.5) ms + ack delay), min {cs.MinRttMs:F0} ms, rto {cs.RtoMs:F0} ms, loss {cs.Loss * 100:F0} % (last second), duplicates dropped {cs.DuplicatePackets}");
});

// ── 3. ReliableUnordered ──
Section("reliable-unordered", () =>
{
    var (rig, host, client, sim) = MakePair(reg, Cfg(), seed: 3);
    sim.Set(latencyMs: 40, jitterMs: 25, loss: 0.20, duplicate: 0.10, reorder: 0.10);
    bool joined = rig.Until(() => client.IsConnected, 20);
    const int N = 2000;
    var count = new int[N]; int got = 0, bad = 0, early = 0, maxSeen = -1;
    host.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => { if ((uint)m.Index < N) count[m.Index]++; got++; if (!m.ContentOk) bad++; if (m.Index < maxSeen) early++; maxSeen = Math.Max(maxSeen, m.Index); });
    double t0 = rig.T; int sent = 0;
    while (joined && rig.T - t0 < 120 && got < N)
    {
        for (int k = 0; k < 25 && sent < N; k++, sent++) { var m = SeqMsg.Make(sent); client.SendToHost(in m, NetChannel.ReliableUnordered); }
        rig.Step();
    }
    Gate.Check("ReliableUnordered: exactly once", joined && got == N && count.All(c => c == 1) && bad == 0,
        $"{N} messages ({N / 7 + 1} fragmented): received {got}, each exactly once {count.All(c => c == 1)}, corrupt {bad}; {early} arrived after a later one (unordered delivery); {rig.T - t0:F1} s simulated");
});

// ── 4. UnreliableSequenced ──
Section("unreliable-sequenced", () =>
{
    var (rig, host, client, sim) = MakePair(reg, Cfg(), seed: 4);
    bool joined = rig.Until(() => client.IsConnected, 5);
    sim.Set(latencyMs: 30, jitterMs: 40, loss: 0.10, duplicate: 0.10, reorder: 0.20);
    int last = -1, older = 0, got = 0, sent = 0;
    host.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => { if (m.Index <= last) older++; last = Math.Max(last, m.Index); got++; });
    for (int frame = 0; frame < 600; frame++)
    {
        for (int k = 0; k < 3; k++) { var m = new SeqMsg { Index = sent++, Size = 4 }; client.SendToHost(in m, NetChannel.UnreliableSequenced); }
        rig.Step();
    }
    rig.Until(() => false, 1);
    var hs = host.Players.First(p => !p.IsLocal).Connection!.Stats;
    Gate.Check("UnreliableSequenced never delivers older after newer", joined && older == 0 && got > sent / 4 && hs.SequencedDropped > 0,
        $"{sent} sent, {got} delivered ({got * 100.0 / sent:F0} %), older-after-newer {older}; {hs.SequencedDropped} late ones dropped by the channel (reordering 20 %, jitter 40 ms)");
});

// ── 5. fragmentation: 2 MB under 10 % loss, 4 MB clean ──
Section("fragmentation", () =>
{
    var cfg = Cfg();
    var (rig, host, client, sim) = MakePair(reg, cfg, seed: 5);
    bool joined = rig.Until(() => client.IsConnected, 5);
    sim.Set(latencyMs: 30, jitterMs: 10, loss: 0.10, duplicate: 0.02, reorder: 0.05);
    var blob = new byte[2 << 20]; new Random(5).NextBytes(blob);
    ulong want = BlobMsg.Fnv(blob);
    int gotLen = -1; ulong gotHash = 0; double tDone = 0;
    client.On<BlobMsg>((NetPlayer f, ref BlobMsg m) => { gotLen = m.Length; gotHash = m.Hash; tDone = rig.T; });
    var cp = host.Players.First(p => !p.IsLocal);
    double t0 = rig.T;
    var msg = new BlobMsg { Data = blob, Length = blob.Length };
    bool queued = host.Send(cp, in msg);
    rig.Until(() => gotLen >= 0, 60);
    var hs = cp.Connection!.Stats;
    double secs = tDone - t0;
    int frags = (blob.Length + cfg.FragmentSize - 1) / cfg.FragmentSize;
    Gate.Check("2 MB message fragmented + reassembled under 10 % loss", joined && queued && gotLen == blob.Length && gotHash == want,
        $"{blob.Length / 1048576.0:F0} MB = {frags} fragments of {cfg.FragmentSize} B: delivered intact {gotHash == want} in {secs:F2} s simulated ({blob.Length / secs / 1048576:F2} MB/s; cap {cfg.BandwidthLimit / 1048576.0:F0} MB/s); {hs.Resends} fragments resent, {sim.Lost} of {sim.Passed} datagrams lost");
    Gate.Check("bandwidth cap holds", secs > 0 && blob.Length / secs <= cfg.BandwidthLimit * 1.1, $"{blob.Length / secs / 1048576:F2} MB/s ≤ 1.1 × {cfg.BandwidthLimit / 1048576.0:F0} MB/s");

    // 4 MB on a clean link (the world state a joining player receives)
    sim.Set();
    var big = new byte[4 << 20]; new Random(6).NextBytes(big);
    ulong want4 = BlobMsg.Fnv(big);
    gotLen = -1;
    t0 = rig.T;
    var msg4 = new BlobMsg { Data = big, Length = big.Length };
    host.Send(cp, in msg4);
    rig.Until(() => gotLen >= 0, 30);
    rig.Until(() => cp.Connection.ReliablePendingBytes == 0, 1);
    Gate.Check("4 MB message (clean link)", gotLen == big.Length && gotHash == want4 && cp.Connection.ReliablePendingBytes == 0,
        $"delivered intact in {tDone - t0:F2} s simulated at the 4 MB/s cap; the host's reliable queue drains to {cp.Connection.ReliablePendingBytes} B once acknowledged");
});

// ── 6. handshake refusals ──
Section("handshake", () =>
{
    (NetDisconnectReason Reason, string? Text, int HostConns, long Rejected) Try(Action<NetConfig> hostCfg, Action<NetConfig> clientCfg, NetMessageRegistry? clientReg = null, string? password = null, string name = "Matthias", int extraClients = 0)
    {
        var rig = new Rig();
        var hc = Cfg(); hostCfg(hc);
        var ht = rig.Net.CreateEndpoint();
        var host = rig.Add(ht, reg, hc);
        host.ApproveJoin = req => req.Name == "Judas" ? "not in this abbey" : null;
        host.StartHost("Konrad");
        for (int i = 0; i < extraClients; i++) { var e = rig.Add(rig.Net.CreateEndpoint(), reg, Cfg()); e.Connect(ht.LocalAddress, "early" + i); }
        rig.Until(() => host.Players.Count == 1 + extraClients, 3);
        var cc = Cfg(); clientCfg(cc);
        var client = rig.Add(rig.Net.CreateEndpoint(), clientReg ?? reg, cc);
        NetDisconnectReason why = NetDisconnectReason.None; string? text = null;
        client.Disconnected += (r, t) => { why = r; text = t; };
        client.Connect(ht.LocalAddress, name, password);
        rig.Until(() => why != NetDisconnectReason.None || client.IsConnected, 3);
        return (client.IsConnected ? NetDisconnectReason.None : why, text, host.Connections.Count(c => c.State == NetConnectionState.Connected), host.JoinsRejected);
    }
    var otherReg = new NetMessageRegistry().Register<SeqMsg>(1).Register<BlobMsg>(2).Register<MoveMsg>(3, NetChannel.Unreliable).Register<ExtraMsg>(4);
    var proto = Try(_ => { }, _ => { }, clientReg: otherReg);
    var pw = Try(h => h.Password = "abbey", _ => { }, password: "wrong");
    var nopw = Try(h => h.Password = "abbey", _ => { });
    var okpw = Try(h => h.Password = "abbey", _ => { }, password: "abbey");
    var full = Try(h => h.MaxPlayers = 2, _ => { }, extraClients: 1);
    var game = Try(_ => { }, c => c.GameId = "another-game");
    var ver = Try(_ => { }, c => c.GameVersion = "0.9");
    var app = Try(_ => { }, _ => { }, name: "Judas");
    Gate.Check("refused: wrong protocol hash", proto.Reason == NetDisconnectReason.WrongProtocol && proto.HostConns == 0 && proto.Rejected > 0, $"{proto.Reason} (the client registry has one more message); host keeps {proto.HostConns} connections");
    Gate.Check("refused: wrong / missing password; right one joins", pw.Reason == NetDisconnectReason.WrongPassword && nopw.Reason == NetDisconnectReason.WrongPassword && okpw.Reason == NetDisconnectReason.None && okpw.HostConns == 1,
        $"wrong → {pw.Reason}, none → {nopw.Reason}, right → joined ({okpw.HostConns} connection)");
    Gate.Check("refused: full server", full.Reason == NetDisconnectReason.ServerFull && full.HostConns == 1, $"MaxPlayers 2 with one client in: {full.Reason}");
    Gate.Check("refused: wrong game / version / ApproveJoin", game.Reason == NetDisconnectReason.WrongGame && ver.Reason == NetDisconnectReason.WrongVersion && ver.Text == "1.0"
        && app.Reason == NetDisconnectReason.Refused && app.Text == "not in this abbey",
        $"game → {game.Reason}, version → {ver.Reason} (host has '{ver.Text}'), ApproveJoin → {app.Reason} '{app.Text}'");
});

// ── 7. timeouts and disconnects ──
Section("timeouts", () =>
{
    var cfg = Cfg(); cfg.TimeoutSeconds = 1.0; cfg.PingInterval = 0.25; cfg.HandshakeTimeoutSeconds = 1.0;
    {
        var (rig, host, client, sim) = MakePair(reg, cfg, seed: 7);
        rig.Until(() => client.IsConnected, 3);
        NetDisconnectReason left = default, cut = default; double tLeft = 0, tCut = 0;
        host.PlayerLeft += (p, r) => { left = r; tLeft = rig.T; };
        client.Disconnected += (r, t) => { cut = r; tCut = rig.T; };
        rig.Until(() => false, 2);   // idle: keepalives hold the link
        bool alive = client.IsConnected && host.Players.Count == 2;
        double t0 = rig.T;
        sim.Loss = 1.0;
        rig.Until(() => left != default && cut != default, 5);
        Gate.Check("dead link times out on both sides", alive && left == NetDisconnectReason.Timeout && cut == NetDisconnectReason.Timeout,
            $"idle 2 s with keepalives: alive {alive}; then 100 % loss: host PlayerLeft({left}) after {tLeft - t0:F2} s, client Disconnected({cut}) after {tCut - t0:F2} s (timeout {cfg.TimeoutSeconds} s)");
    }
    {
        var (rig, host, client, _) = MakePair(reg, cfg, seed: 8);
        rig.Until(() => client.IsConnected, 3);
        NetDisconnectReason left = default; double t0 = rig.T, tl = 0;
        host.PlayerLeft += (p, r) => { left = r; tl = rig.T; };
        client.Disconnect();
        rig.Until(() => left != default, 2);
        Gate.Check("client leaves: host sees Left at once", left == NetDisconnectReason.Left && client.DisconnectReason == NetDisconnectReason.Requested && host.Players.Count == 1,
            $"host PlayerLeft({left}) after {(tl - t0) * 1000:F0} ms; client reason {client.DisconnectReason}");
    }
    {
        var (rig, host, client, _) = MakePair(reg, cfg, seed: 9);
        rig.Until(() => client.IsConnected, 3);
        NetDisconnectReason why = default; string? text = null;
        client.Disconnected += (r, t) => { why = r; text = t; };
        host.Kick(host.Players.First(p => !p.IsLocal), "heresy");
        rig.Until(() => why != default, 2);
        Gate.Check("kick", why == NetDisconnectReason.Kicked && text == "heresy" && host.Players.Count == 1, $"client Disconnected({why}, '{text}')");
    }
    {
        var rig = new Rig();
        var ht = rig.Net.CreateEndpoint();
        var host = rig.Add(ht, reg, cfg); host.StartHost("Konrad");
        var a = rig.Add(rig.Net.CreateEndpoint(), reg, cfg); a.Connect(ht.LocalAddress, "A");
        var b = rig.Add(rig.Net.CreateEndpoint(), reg, cfg); b.Connect(ht.LocalAddress, "B");
        rig.Until(() => a.IsConnected && b.IsConnected && a.Players.Count == 3 && b.Players.Count == 3, 3);
        bool lists = a.Players.Select(p => p.Name).SequenceEqual(new[] { "Konrad", "A", "B" }) && b.LocalPlayer!.Name == "B";
        host.Disconnect();
        rig.Until(() => a.State == NetSessionState.Disconnected && b.State == NetSessionState.Disconnected, 2);
        Gate.Check("host closes: every client gets HostClosed", a.DisconnectReason == NetDisconnectReason.HostClosed && b.DisconnectReason == NetDisconnectReason.HostClosed && lists,
            $"A {a.DisconnectReason}, B {b.DisconnectReason}; player lists agreed before ({string.Join(", ", a.Players.Select(p => p.Name))})");
    }
    {
        var rig = new Rig();
        var nobody = rig.Net.CreateEndpoint();   // an address with no session behind it
        var client = rig.Add(rig.Net.CreateEndpoint(), reg, cfg);
        double t0 = rig.T, tf = 0; NetDisconnectReason why = default;
        client.Disconnected += (r, _) => { why = r; tf = rig.T; };
        client.Connect(nobody.LocalAddress, "lost");
        rig.Until(() => why != default, 3);
        Gate.Check("handshake timeout", why == NetDisconnectReason.HandshakeTimeout, $"Disconnected({why}) after {tf - t0:F2} s (HandshakeTimeoutSeconds {cfg.HandshakeTimeoutSeconds})");
    }
    {
        // a client restarted on the same address (same socket here): its new Hello (new salt) replaces the old connection
        var rig = new Rig();
        var ht = rig.Net.CreateEndpoint();
        var host = rig.Add(ht, reg, cfg); host.StartHost("Konrad");
        var ct = rig.Net.CreateEndpoint();
        var first = rig.Add(ct, reg, cfg); first.Connect(ht.LocalAddress, "Old");
        rig.Until(() => first.IsConnected, 3);
        rig.Sessions.Remove(first);   // "crashed": never says goodbye
        NetDisconnectReason oldWhy = default;
        host.PlayerLeft += (p, r) => { if (p.Name == "Old") oldWhy = r; };
        var second = rig.Add(ct, reg, cfg); second.Connect(ht.LocalAddress, "New");
        rig.Until(() => second.IsConnected, 3);
        Gate.Check("restarted client replaces its old connection", second.IsConnected && oldWhy == NetDisconnectReason.Replaced && host.Players.Count == 2,
            $"new session joined {second.IsConnected}; old player left with {oldWhy}; host players: {string.Join(", ", host.Players.Select(p => p.Name))}");
    }
});

// ── 8. zero allocation per message ──
Section("allocation", () =>
{
    var cfg = Cfg(); cfg.BandwidthLimit = 0;
    var rig = new Rig();
    var ht = rig.Net.CreateEndpoint();
    var host = rig.Add(ht, reg, cfg); host.StartHost("Konrad");
    var client = rig.Add(rig.Net.CreateEndpoint(), reg, cfg); client.Connect(ht.LocalAddress, "Matthias");
    rig.Until(() => client.IsConnected, 3);
    var counter = new Counter();
    host.On<MoveMsg>(counter.OnHost);
    client.On<MoveMsg>(counter.OnClient);
    var cp = host.Players.First(p => !p.IsLocal);
    const int PerFrame = 25;   // per channel and direction: 100 messages per direction per frame
    for (int f = 0; f < 300; f++) AllocFrame(rig, host, client, cp, PerFrame, f);   // warm up (pools, queues, JIT)
    counter.Reset();
    long total0 = GC.GetTotalAllocatedBytes(precise: true), thread0 = GC.GetAllocatedBytesForCurrentThread();
    const int Frames = 100;
    for (int f = 0; f < Frames; f++) AllocFrame(rig, host, client, cp, PerFrame, f);
    long thread1 = GC.GetAllocatedBytesForCurrentThread(), total1 = GC.GetTotalAllocatedBytes(precise: true);
    rig.Step(); rig.Step();
    int sentEach = Frames * PerFrame * 4;
    long bytes = total1 - total0, tbytes = thread1 - thread0;
    Gate.Check("zero allocation per message (send + receive hot paths)", bytes < 4096 && counter.Host >= sentEach - 4 * PerFrame && counter.Client >= sentEach - 4 * PerFrame,
        $"{sentEach} messages each way over the 4 channels (struct with quantized Vector3 + quaternion): {bytes} B allocated process-wide, {tbytes} B on this thread ({bytes / (2.0 * sentEach):F3} B/message); delivered host {counter.Host}, client {counter.Client}");
});

// ── 9. a real UDP session on localhost ──
Section("udp", () =>
{
    var cfg = Cfg();
    using var hostT = UdpTransport.Bind(0, IPAddress.Loopback);
    using var clientT = UdpTransport.Bind(0, IPAddress.Loopback);
    var sw = Stopwatch.StartNew();
    double hLast = 0, cLast = 0;
    var host = new NetSession(hostT, reg, cfg) { Clock = () => hLast = sw.Elapsed.TotalSeconds };
    var client = new NetSession(clientT, reg, cfg) { Clock = () => cLast = sw.Elapsed.TotalSeconds + 1234.5 };   // another clock origin
    host.StartHost("Konrad");
    client.Connect(NetAddress.IPv4(0x7F000001, hostT.Port), "Matthias");
    double next = 0;
    void Frame() { while (sw.Elapsed.TotalSeconds < next) Thread.Sleep(1); next = sw.Elapsed.TotalSeconds + 1 / 60.0; host.Update(); client.Update(); }
    double t0 = sw.Elapsed.TotalSeconds;
    while (!client.IsConnected && sw.Elapsed.TotalSeconds - t0 < 5) Frame();
    double joinMs = (sw.Elapsed.TotalSeconds - t0) * 1000;
    // 2 s at 60 fps: pings, clock sync
    double tEnd = sw.Elapsed.TotalSeconds + 2.0, worstErr = 0;
    while (sw.Elapsed.TotalSeconds < tEnd)
    {
        Frame();
        double trueHost = host.HostTime + ((cLast - 1234.5) - hLast);
        if (client.ClockSynced) worstErr = Math.Max(worstErr, Math.Abs(client.HostTime - trueHost));
    }
    double err = Math.Abs(client.HostTime - (host.HostTime + ((cLast - 1234.5) - hLast)));
    var cs = client.HostConnection!.Stats;
    Gate.Check("UDP session on localhost (two sockets)", client.IsConnected && host.Players.Count == 2 && cs.RttMs > 0,
        $"host {hostT.LocalAddress}, client {clientT.LocalAddress}; joined in {joinMs:F0} ms; RTT {cs.RttMs:F1} ms ±{cs.JitterMs:F1} (min {cs.MinRttMs:F1}; at 60 fps it includes up to a frame of ack delay each way), ping RTT {client.HostConnection.PingRtt * 1000:F1} ms");
    Gate.Check("clock sync (client estimates host time)", client.ClockSynced && err < 0.010, $"error now {err * 1000:F2} ms, worst after sync {worstErr * 1000:F2} ms (other clock origin +1 234.5 s); host tick {host.HostTick}, client estimate {client.HostTick}");

    // reliable traffic + 1 MB
    int got = 0, order = 0, next2 = 0; int blobLen = -1; ulong blobHash = 0;
    host.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => { got++; if (m.Index != next2) order++; next2 = m.Index + 1; });
    client.On<BlobMsg>((NetPlayer f, ref BlobMsg m) => { blobLen = m.Length; blobHash = m.Hash; });
    var blob = new byte[1 << 20]; new Random(9).NextBytes(blob);
    var cp = host.Players.First(p => !p.IsLocal);
    var bm = new BlobMsg { Data = blob, Length = blob.Length };
    double tb = sw.Elapsed.TotalSeconds;
    host.Send(cp, in bm);
    int sent = 0;
    while ((got < 2000 || blobLen < 0) && sw.Elapsed.TotalSeconds - tb < 10)
    {
        for (int k = 0; k < 40 && sent < 2000; k++, sent++) { var m = SeqMsg.Make(sent); client.SendToHost(in m); }
        Frame();
    }
    Gate.Check("UDP: 2 000 ordered messages + 1 MB", got == 2000 && order == 0 && blobLen == blob.Length && blobHash == BlobMsg.Fnv(blob),
        $"{got} in order (errors {order}); 1 MB intact {blobHash == BlobMsg.Fnv(blob)} in {(sw.Elapsed.TotalSeconds - tb) * 1000:F0} ms; datagrams in host {hostT.DatagramsIn} client {clientT.DatagramsIn}, dropped (queue full) {hostT.DatagramsDropped + clientT.DatagramsDropped}");

    // allocation on the UDP path (the receive threads included: process-wide)
    var counter = new Counter();
    host.On<MoveMsg>(counter.OnHost);
    client.On<MoveMsg>(counter.OnClient);
    for (int f = 0; f < 120; f++) { UdpFrame(host, client, cp, 25, f); Thread.Sleep(1); }
    Thread.Sleep(50);
    counter.Reset();
    long a0 = GC.GetTotalAllocatedBytes(precise: true);
    for (int f = 0; f < 100; f++) { UdpFrame(host, client, cp, 25, f); Thread.Sleep(1); }
    long a1 = GC.GetTotalAllocatedBytes(precise: true);
    for (int f = 0; f < 30; f++) { host.Update(); client.Update(); Thread.Sleep(2); }
    int each = 100 * 25 * 4;
    Gate.Check("UDP hot path allocation (all threads)", a1 - a0 < 16 * 1024 && counter.Host > each * 9 / 10 && counter.Client > each * 9 / 10,
        $"{each} messages each way over real sockets: {a1 - a0} B allocated process-wide ({(a1 - a0) / (2.0 * each):F3} B/message, receive threads included); delivered host {counter.Host}, client {counter.Client}");
    client.Disconnect(); host.Disconnect();
});

// ── 10. LAN discovery ──
Section("lan", () =>
{
    var cfg = Cfg();
    int dport = 47_000 + Environment.ProcessId % 900;
    using var hostT = UdpTransport.Bind(0);
    var host = new NetSession(hostT, reg, cfg);
    host.StartHost("Konrad");
    var responder = host.AdvertiseOnLan(dport);
    using var lan = new LanDiscovery(cfg.GameId, dport);
    var sw = Stopwatch.StartNew(); double lastProbe = -1;
    while (lan.Hosts.Count == 0 && sw.Elapsed.TotalSeconds < 3)
    {
        if (sw.Elapsed.TotalSeconds - lastProbe > 0.5) { lan.Probe(); lastProbe = sw.Elapsed.TotalSeconds; }
        host.Update(); lan.Update(); Thread.Sleep(5);
    }
    var h = lan.Hosts.FirstOrDefault();
    Gate.Check("LAN discovery: the host is listed", h != null && h.SessionName == cfg.SessionName && h.Players == 1 && h.MaxPlayers == cfg.MaxPlayers && h.Address.Port == hostT.Port && h.HostPlayer == "Konrad",
        h == null ? $"nothing heard ({lan.ProbesSent} probes to {string.Join(", ", LanDiscovery.BroadcastTargets())})"
                  : $"'{h.SessionName}' by {h.HostPlayer}, {h.Players}/{h.MaxPlayers}, at {h.Address} (game port {hostT.Port}), answer in {h.PingMs:F1} ms; {lan.ProbesSent} probes sent, {responder.ProbesAnswered} answered, {lan.AnswersReceived} answers");
    if (h == null) return;
    using var ct = UdpTransport.Bind(0);
    var client = new NetSession(ct, reg, cfg);
    client.Connect(h.Address, "Matthias");
    sw.Restart();
    while (!client.IsConnected && sw.Elapsed.TotalSeconds < 3) { host.Update(); client.Update(); Thread.Sleep(2); }
    lan.Probe();
    sw.Restart();
    while (sw.Elapsed.TotalSeconds < 1 && lan.Hosts[0].Players != 2) { host.Update(); client.Update(); lan.Update(); Thread.Sleep(5); }
    Gate.Check("LAN discovery: join through the listed address", client.IsConnected && lan.Hosts[0].Players == 2, $"joined {client.IsConnected}; the listing now shows {lan.Hosts[0].Players} players");
    client.Disconnect(); host.Disconnect(); host.Dispose();
});

// ── 11. a message transport (reliable itself): the channel layer is bypassed ──
Section("message-transport", () =>
{
    var cfg = Cfg();
    var rig = new Rig();
    var ht = rig.Net.CreateMessageEndpoint(16 * 1024);
    var host = rig.Add(ht, reg, cfg); host.StartHost("Konrad");
    var client = rig.Add(rig.Net.CreateMessageEndpoint(16 * 1024), reg, cfg);
    var joinedNames = new List<string>();
    client.PlayerJoined += p => joinedNames.Add(p.Name);
    client.Connect(ht.LocalAddress, "Matthias");
    rig.Until(() => client.IsConnected, 2);
    int got = 0, order = 0, next = 0, blobLen = -1; ulong blobHash = 0;
    host.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => { got++; if (m.Index != next) order++; next = m.Index + 1; });
    client.On<BlobMsg>((NetPlayer f, ref BlobMsg m) => { blobLen = m.Length; blobHash = m.Hash; });
    for (int i = 0; i < 500; i++) { var m = SeqMsg.Make(i); client.SendToHost(in m); }
    var blob = new byte[1 << 20]; new Random(11).NextBytes(blob);
    var cp = host.Players.First(p => !p.IsLocal);
    var bm = new BlobMsg { Data = blob, Length = blob.Length };
    host.Send(cp, in bm);
    rig.Until(() => got == 500 && blobLen >= 0, 3);
    // refusal over the message transport
    var hc2 = Cfg(); hc2.Password = "abbey";
    var rig2 = new Rig();
    var ht2 = rig2.Net.CreateMessageEndpoint();
    var host2 = rig2.Add(ht2, reg, hc2); host2.StartHost("Konrad");
    var c2 = rig2.Add(rig2.Net.CreateMessageEndpoint(), reg, Cfg());
    NetDisconnectReason why = default; c2.Disconnected += (r, _) => why = r;
    c2.Connect(ht2.LocalAddress, "Matthias", "wrong");
    rig2.Until(() => why != default, 2);
    // leave
    NetDisconnectReason left = default; host.PlayerLeft += (p, r) => left = r;
    client.Disconnect();
    rig.Until(() => left != default, 2);
    Gate.Check("message transport: join, order, 1 MB split, refusal, leave", got == 500 && order == 0 && blobLen == blob.Length && blobHash == BlobMsg.Fnv(blob)
        && joinedNames.SequenceEqual(new[] { "Konrad", "Matthias" }) && why == NetDisconnectReason.WrongPassword && left == NetDisconnectReason.Left,
        $"PlayerJoined on the client: {string.Join(", ", joinedNames)}; 500 ordered (errors {order}); 1 MB over 16 KB messages intact {blobHash == BlobMsg.Fnv(blob)}; wrong password → {why}; leave → host sees {left}");
});

// ── 12. fuzz ──
Section("fuzz", () =>
{
    var cfg = Cfg();
    var rig = new Rig();
    var ht = rig.Net.CreateEndpoint();
    var hostTap = new Tap(ht);
    var host = rig.Add(hostTap, reg, cfg); host.StartHost("Konrad");
    var ctRaw = rig.Net.CreateEndpoint();
    var clientTap = new Tap(ctRaw);
    var client = rig.Add(clientTap, reg, cfg);
    client.Connect(ht.LocalAddress, "Matthias");
    rig.Until(() => client.IsConnected, 3);
    int got = 0;
    host.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => got++);
    client.On<SeqMsg>((NetPlayer f, ref SeqMsg m) => got++);
    hostTap.Record = clientTap.Record = true;
    var cp = host.Players.First(p => !p.IsLocal);
    for (int i = 0; i < 300; i++) { var m = SeqMsg.Make(i); client.SendToHost(in m, (NetChannel)(i % 4)); host.Send(cp, in m, (NetChannel)(i % 4)); if (i % 10 == 0) rig.Step(); }
    rig.Until(() => false, 0.5);
    hostTap.Record = clientTap.Record = false;
    var rng = new Random(12);
    int threw = 0, injected = 0;
    var junk = new byte[1600];
    for (int k = 0; k < 30_000; k++)
    {
        byte[] pkt; int len;
        int mode = k % 3;
        var src = mode == 2 ? hostTap.Sent : clientTap.Sent;
        if (mode == 0 || src.Count == 0) { rng.NextBytes(junk); len = rng.Next(junk.Length); if (len > 0 && rng.Next(2) == 0) junk[0] = (byte)(0xB0 + rng.Next(6)); pkt = junk; }
        else
        {
            var orig = src[rng.Next(src.Count)];
            pkt = junk; len = Math.Min(junk.Length, orig.Length + rng.Next(-8, 9)); if (len < 0) len = 0;
            orig.AsSpan(0, Math.Min(orig.Length, len)).CopyTo(junk);
            int flips = 1 + rng.Next(4);
            for (int f = 0; f < flips && len > 13; f++) junk[13 + rng.Next(len - 13)] ^= (byte)(1 << rng.Next(8));   // keep the header: the salt passes
        }
        var from = mode == 0 ? NetAddress.Loopback(1000 + rng.Next(50)) : (mode == 1 ? ctRaw.LocalAddress : ht.LocalAddress);
        var to = mode == 2 ? ctRaw.LocalAddress : ht.LocalAddress;
        if (rig.Net.Inject(from, to, pkt.AsSpan(0, len))) injected++;
        if (k % 200 == 0) { try { rig.Step(); } catch { threw++; } }
    }
    try { rig.Until(() => false, 0.5); } catch { threw++; }
    long dropped = host.MalformedDatagrams + host.UnknownDatagrams + host.MalformedMessages + client.MalformedDatagrams + client.UnknownDatagrams + client.MalformedMessages
                   + host.Connections.Sum(c => c.Stats.Malformed + c.Stats.StalePackets) + (client.HostConnection?.Stats.Malformed ?? 0);
    // a fresh pair on the same network still works
    var (rig2, h2, c2, _) = MakePair(reg, cfg, seed: 13);
    bool fresh = rig2.Until(() => c2.IsConnected, 3);
    Gate.Check("fuzz: garbage and mutated datagrams never throw", threw == 0 && dropped > 0 && fresh,
        $"{injected} injected (random, and mutated real packets with valid salts from the peer's address): {threw} exceptions; dropped/counted {dropped}; host still {host.State} with {host.Players.Count} players, client {client.State} ({client.DisconnectReason}); a fresh pair joins {fresh}");
});

return Gate.Report("Net gate: all checks passed", "Net gate FAILED");

// ── helpers ──

static (Rig Rig, NetSession Host, NetSession Client, NetSim Sim) MakePair(NetMessageRegistry reg, NetConfig cfg, int seed)
{
    var rig = new Rig();
    var ht = rig.Net.CreateEndpoint();
    var host = rig.Add(ht, reg, cfg);
    host.StartHost("Konrad");
    var sim = rig.Sim(rig.Net.CreateEndpoint(), seed);
    var client = rig.Add(sim, reg, cfg);
    client.Connect(ht.LocalAddress, "Matthias");
    return (rig, host, client, sim);
}

static void AllocFrame(Rig rig, NetSession host, NetSession client, NetPlayer cp, int perFrame, int frame)
{
    for (int k = 0; k < perFrame; k++)
    {
        var m = new MoveMsg { Id = frame * perFrame + k, Pos = new Vector3(k, 2, -k), Rot = Quaternion.CreateFromYawPitchRoll(k * 0.1f, 0, 0), Hp = 50, Crouch = (k & 1) == 0 };
        client.SendToHost(in m, NetChannel.Unreliable);
        client.SendToHost(in m, NetChannel.UnreliableSequenced);
        client.SendToHost(in m, NetChannel.ReliableOrdered);
        client.SendToHost(in m, NetChannel.ReliableUnordered);
        host.Send(cp, in m, NetChannel.Unreliable);
        host.Send(cp, in m, NetChannel.UnreliableSequenced);
        host.Send(cp, in m, NetChannel.ReliableOrdered);
        host.Send(cp, in m, NetChannel.ReliableUnordered);
    }
    rig.Step();
}

static void UdpFrame(NetSession host, NetSession client, NetPlayer cp, int perFrame, int frame)
{
    for (int k = 0; k < perFrame; k++)
    {
        var m = new MoveMsg { Id = frame * perFrame + k, Pos = new Vector3(k, 2, -k), Rot = Quaternion.Identity, Hp = 50 };
        client.SendToHost(in m, NetChannel.Unreliable);
        client.SendToHost(in m, NetChannel.UnreliableSequenced);
        client.SendToHost(in m, NetChannel.ReliableOrdered);
        client.SendToHost(in m, NetChannel.ReliableUnordered);
        host.Send(cp, in m, NetChannel.Unreliable);
        host.Send(cp, in m, NetChannel.UnreliableSequenced);
        host.Send(cp, in m, NetChannel.ReliableOrdered);
        host.Send(cp, in m, NetChannel.ReliableUnordered);
    }
    host.Update();
    client.Update();
}

static Quaternion RandomRotation(Random rng)
{
    // Shoemake: uniform on SO(3)
    double u1 = rng.NextDouble(), u2 = rng.NextDouble() * 2 * Math.PI, u3 = rng.NextDouble() * 2 * Math.PI;
    double a = Math.Sqrt(1 - u1), b = Math.Sqrt(u1);
    return new Quaternion((float)(a * Math.Sin(u2)), (float)(a * Math.Cos(u2)), (float)(b * Math.Sin(u3)), (float)(b * Math.Cos(u3)));
}

static double AngleDeg(Quaternion a, Quaternion b)
{
    double d = Math.Abs((double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z + (double)a.W * b.W);
    return 2 * Math.Acos(Math.Min(1.0, d)) * 180 / Math.PI;
}

static void WriteAll(ref NetWriter w)
{
    foreach (var u in CodecData.VarU) w.WriteVarUInt(u);
    foreach (var s in CodecData.VarS) w.WriteVarInt(s);
    w.WriteBool(true); w.WriteBool(false); w.WriteBits(0x15, 5); w.WriteBool(true);
    w.WriteBits(0x3, 2);                // a partial byte, then a byte-aligned write pads it
    w.WriteByte(0xAB); w.WriteSByte(-5); w.WriteUInt16(0xBEEF); w.WriteInt16(-2); w.WriteInt32(-123456); w.WriteUInt32(0xDEADBEEF);
    w.WriteUInt64(0x0123456789ABCDEF); w.WriteInt64(long.MinValue);
    w.WriteFloat(3.25f); w.WriteFloat(float.NaN); w.WriteFloat(float.NegativeInfinity); w.WriteDouble(Math.PI);
    w.WriteString(null); w.WriteString(""); w.WriteString("priest"); w.WriteString(CodecData.Unicode);
    w.WriteBytes(new byte[] { 1, 2, 3 }); w.WriteBytes(ReadOnlySpan<byte>.Empty); w.WriteRaw(new byte[] { 9, 8, 7, 6 });
    w.WriteBits(ulong.MaxValue, 64); w.WriteBits(0x1FFFF, 17); w.WriteBits(0x123456789UL, 33);
    w.WriteVector3(new Vector3(1.5f, -2.25f, 1e6f));
    w.WriteQuaternionFull(new Quaternion(0.1f, 0.2f, 0.3f, 0.9f));
    w.WriteVarInt(-1);
}

static string ReadAll(ref NetReader r)
{
    foreach (var u in CodecData.VarU) { var v = r.ReadVarUInt(); if (v != u && !r.Failed) return $"varuint {u} → {v}"; }
    foreach (var s in CodecData.VarS) { var v = r.ReadVarInt(); if (v != s && !r.Failed) return $"varint {s} → {v}"; }
    if (!r.Failed && (!r.ReadBool() | r.ReadBool() | r.ReadBits(5) != 0x15 | !r.ReadBool())) return "bits";
    if (!r.Failed && r.ReadBits(2) != 3) return "bits 2";
    if (!r.Failed && (r.ReadByte() != 0xAB | r.ReadSByte() != -5 | r.ReadUInt16() != 0xBEEF | r.ReadInt16() != -2 | r.ReadInt32() != -123456 | r.ReadUInt32() != 0xDEADBEEF)) return "fixed ints";
    if (!r.Failed && (r.ReadUInt64() != 0x0123456789ABCDEF | r.ReadInt64() != long.MinValue)) return "64-bit ints";
    if (!r.Failed && (r.ReadFloat() != 3.25f | !float.IsNaN(r.ReadFloat()) | !float.IsNegativeInfinity(r.ReadFloat()) | r.ReadDouble() != Math.PI)) return "floats";
    if (!r.Failed && (r.ReadString() != null | r.ReadString() != "" | r.ReadString() != "priest")) return "strings";
    if (!r.Failed) { Span<char> cs = stackalloc char[64]; int n = r.ReadString(cs); if (!r.Failed && cs[..n].ToString() != CodecData.Unicode) return "unicode"; }
    if (!r.Failed && (!r.ReadBytes().SequenceEqual(new byte[] { 1, 2, 3 }) | r.ReadBytes().Length != 0 | !r.ReadRaw(4).SequenceEqual(new byte[] { 9, 8, 7, 6 }))) return "spans";
    if (!r.Failed && (r.ReadBits(64) != ulong.MaxValue | r.ReadBits(17) != 0x1FFFF | r.ReadBits(33) != 0x123456789UL)) return "wide bits";
    if (!r.Failed && r.ReadVector3() != new Vector3(1.5f, -2.25f, 1e6f)) return "vector3";
    if (!r.Failed && r.ReadQuaternionFull() != new Quaternion(0.1f, 0.2f, 0.3f, 0.9f)) return "quaternion";
    if (!r.Failed && r.ReadVarInt() != -1) return "tail";
    return "";
}

// ── test messages ──

static class CodecData
{
    public static readonly ulong[] VarU = { 0, 1, 127, 128, 255, 300, 16383, 16384, 2097151, 2097152, uint.MaxValue, (ulong)uint.MaxValue + 1, long.MaxValue, ulong.MaxValue };
    public static readonly long[] VarS = { 0, -1, 1, -64, 63, -65, 64, int.MinValue, int.MaxValue, long.MinValue, long.MaxValue };
    public const string Unicode = "Ünïcødé ✝ 🜏 Æ";
}

static class Payload
{
    public static readonly byte[] Data = Make();
    static byte[] Make() { var b = new byte[1 << 16]; new Random(42).NextBytes(b); return b; }
}

struct SeqMsg : INetMessage
{
    public int Index, Size;
    public bool ContentOk;
    public static SeqMsg Make(int i) => new() { Index = i, Size = i % 7 == 0 ? 3000 + (i * 37) % 6000 : 8 + (i * 13) % 200 };
    public void Write(ref NetWriter w) { w.WriteVarUInt((uint)Index); w.WriteVarUInt((uint)Size); w.WriteRaw(Payload.Data.AsSpan(Index % 251, Size)); }
    public void Read(ref NetReader r)
    {
        Index = r.ReadVarCount(int.MaxValue);
        Size = r.ReadVarCount(Payload.Data.Length - 256);
        var s = r.ReadRaw(Size);
        ContentOk = !r.Failed && s.SequenceEqual(Payload.Data.AsSpan(Index % 251, Size));
    }
}

sealed class BlobMsg : INetMessage
{
    public byte[]? Data;
    public int Length;
    public ulong Hash;
    public void Write(ref NetWriter w) => w.WriteBytes(Data.AsSpan(0, Length));
    public void Read(ref NetReader r) { var s = r.ReadBytes(16 << 20); Length = r.Failed ? -1 : s.Length; Hash = Fnv(s); }
    public static ulong Fnv(ReadOnlySpan<byte> s) { ulong h = 14695981039346656037UL; foreach (byte b in s) { h ^= b; h *= 1099511628211UL; } return h; }
}

struct MoveMsg : INetMessage
{
    public int Id;
    public Vector3 Pos;
    public Quaternion Rot;
    public float Hp;
    public bool Crouch;
    public void Write(ref NetWriter w) { w.WriteVarUInt((uint)Id); w.WriteVector3(Pos, -512, 512, 18); w.WriteQuaternion(Rot); w.WriteQuantized(Hp, 0, 100, 10); w.WriteBool(Crouch); }
    public void Read(ref NetReader r) { Id = (int)r.ReadVarUInt(); Pos = r.ReadVector3(-512, 512, 18); Rot = r.ReadQuaternion(); Hp = r.ReadQuantized(0, 100, 10); Crouch = r.ReadBool(); }
}

struct ExtraMsg : INetMessage
{
    public int X;
    public void Write(ref NetWriter w) => w.WriteInt32(X);
    public void Read(ref NetReader r) => X = r.ReadInt32();
}

sealed class Counter
{
    public int Host, Client;
    public readonly NetHandler<MoveMsg> OnHost, OnClient;
    public Counter() { OnHost = (NetPlayer f, ref MoveMsg m) => Host++; OnClient = (NetPlayer f, ref MoveMsg m) => Client++; }
    public void Reset() { Host = 0; Client = 0; }
}

/// <summary>Several sessions on one in-process network, on simulated time (60 frames per simulated second).</summary>
sealed class Rig
{
    public double T = 1000;
    public readonly LoopbackNetwork Net = new();
    public readonly List<NetSession> Sessions = new();
    public NetSession Add(INetTransport t, NetMessageRegistry reg, NetConfig cfg)
    {
        var s = new NetSession(t, reg, cfg) { Clock = () => T };
        Sessions.Add(s);
        return s;
    }
    public NetSim Sim(ITransport inner, int seed) => new(inner, seed) { Clock = () => T };
    public void Step()
    {
        T += 1.0 / 60;
        for (int i = 0; i < Sessions.Count; i++) Sessions[i].Update();
    }
    public bool Until(Func<bool> done, double seconds)
    {
        double end = T + seconds;
        while (T < end) { Step(); if (done()) return true; }
        return done();
    }
}

/// <summary>A pass-through datagram transport that records what it sends (fuzz material).</summary>
sealed class Tap : ITransport
{
    private readonly ITransport _inner;
    public readonly List<byte[]> Sent = new();
    public bool Record;
    public Tap(ITransport inner) { _inner = inner; }
    public string Name => "tap";
    public NetAddress LocalAddress => _inner.LocalAddress;
    public int MaxDatagramSize => _inner.MaxDatagramSize;
    public void Send(in NetAddress to, ReadOnlySpan<byte> datagram) { if (Record && Sent.Count < 4000) Sent.Add(datagram.ToArray()); _inner.Send(to, datagram); }
    public bool TryReceive(out NetAddress from, out ReadOnlySpan<byte> datagram) => _inner.TryReceive(out from, out datagram);
    public void Dispose() => _inner.Dispose();
}
