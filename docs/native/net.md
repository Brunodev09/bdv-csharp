# BdvEngine.Net: the engine's multiplayer layer

**Goal.** Co-op for MALLEUS: 2–4 priests in one valley. The layer belongs to the engine, so any engine game can use it, from 2 players to many.

**Decided with the user (2026-11-11):**
- **Transport:** Steam, with a direct IP/LAN transport for tests.
- **Players:** 2–4 priests.
- **Dread:** personal; the group can split up.
- **Server:** a listen server now (the host plays). A headless server comes later, without rework.

**Status (2026-11-11).** Implemented in `src/BdvEngine/Net/` (namespace `BdvEngine.Net`):
- **Phase 1, below replication:** the codec, the transports (UDP with LAN discovery, in-process loopback, the NetSim link
  simulator, the message-transport interface Steam plugs into), channels and reliability, connections and the session
  (handshake, players, typed messages, RPC helpers, clock sync). Gate: `dotnet run -c Release tools/check_net.cs`
  (33 checks, ~6 s).
- **Phase 2, replication** (`Net/Replication/`): `NetIdentity`, `INetState` with the field helpers and the built-in
  transform and anim states, per-client delta snapshots in a byte budget (interest grid, priority accumulators, parallel
  build), interpolation, owned objects with a veto hook, and the prediction plumbing.
  It also adds the packet-acknowledged hook, the engine frame hooks with `AttachToEngine`, and the Net dev tab.
  Gate: `dotnet run -c Release tools/check_net_replication.cs` (16 checks, simulated time).
- **Steam:** `src/BdvEngine.Steam` (see the end of this page).
- **Next:** the MALLEUS co-op on top.

## Layers (each replaceable; nothing above a layer knows what is below it)

```
 game (MALLEUS co-op: players, villagers, doors, hauntings)          ← Examples/Malleus/Net/*                    [next]
 ─────────────────────────────────────────────────────────────────
 Replication  NetIdentity component · INetState (quantized words; generic per-field delta coding) · snapshots   [done]
              per client per tick (Jobs.For / JobSite) · interest grid (relevancy by distance & kind, always-relevant,
              own objects) · priority accumulators · byte budget · interpolation / extrapolation / snapping ·
              owned objects (client-authoritative + veto) · prediction (input stream, echo, reconcile)
 Messages     typed messages (INetMessage, id ↔ type registry, default channel) · RPC (host → one, host → all,  [done]
              client → host; local player dispatched in place) · raw ids for generated codecs · clock sync (host tick)
 Session      NetSession: host / client roles · handshake (protocol hash, game id, version, name, password)      [done]
              players (join, leave, kick, timeouts, reconnect) · join-in-progress = one big reliable message
 Channels     Unreliable · UnreliableSequenced · ReliableOrdered · ReliableUnordered (+ extra channels)          [done]
              (seq / ack / ack bits, late acks, RTT-based resend, fragmentation up to 8 MB, MTU 1200, bandwidth cap,
              stats) — only for raw-datagram transports; transports that are reliable themselves bypass it
 Transport    ITransport: UdpTransport (direct IP, LAN discovery) · LoopbackTransport · NetSim                   [done]
              IMessageTransport: the shape SteamTransport (assembly BdvEngine.Steam) implements ·              [Steam: next]
              LoopbackMessageTransport (tests of that path)
 Codec        NetWriter / NetReader (ref structs over pooled buffers, no allocation per message): bits, varints,  [done]
              quantised floats / vectors, quaternions (smallest-three), UTF-8 strings, string cache, raw spans
```

## Files

| File | What |
|---|---|
| `NetWriter.cs` | `NetWriter` (encoder), `NetQuant` (quantization, smallest-three) |
| `NetReader.cs` | `NetReader` (bounds-checked decoder), `NetStringCache` |
| `NetTypes.cs` | `NetChannel`, `NetDelivery`, `NetRole`, `NetSessionState`, `NetConnectionState`, `NetDisconnectReason`, `NetStats`, `NetConfig` |
| `NetAddress.cs` | `NetAddress`: a value-type endpoint (IPv4, IPv6, loopback id, opaque 64-bit id) |
| `Transport.cs` | `INetTransport`, `ITransport` (datagrams), `IMessageTransport` (reliable messages), the lock-free `DatagramQueue` |
| `UdpTransport.cs` | UDP socket + receive thread |
| `LanDiscovery.cs` | `LanDiscovery` (client: probe, list), `LanResponder` (host), `LanHostInfo` |
| `LoopbackTransport.cs` | `LoopbackNetwork`, `LoopbackTransport`, `LoopbackMessageTransport` |
| `NetSim.cs` | latency / jitter / loss / duplication / reordering wrapper |
| `Channels.cs` | reliable / unreliable senders, ordered / unordered receivers, the byte FIFO |
| `PacketLink.cs` | per-connection packet layer (`PacketLink`) and the message-transport link (`MessageLink`) |
| `NetMessages.cs` | `INetMessage`, `NetMessageRegistry`, handler delegates, `NetPlayer`, `NetConnection` |
| `NetSession.cs` | `NetSession` (+ `SendRawTracked`, `DeliveryListener`, `AttachToEngine`) |
| `NetDebugTab.cs` | the Net dev tab: `INetDebugSink`, `NetDebugTab.Build`, `CreatePanel` (engine ImGui) |
| `Replication/NetFields.cs` | `NetLayout`, `NetDelta` (delta coder, bit varints), fields `NetBool` `NetUInt` `NetInt` `NetFloat` `NetSignedFloat` `NetEnum<T>` |
| `Replication/NetState.cs` | `INetState`, `INetPresented`, `NetStateComponent`, `NetTransformState`, `NetAnimState` |
| `Replication/NetIdentity.cs` | `NetIdentity`, `NetAuthority`, `NetKind`, `NetSpawnInfo`, `NetFactory` |
| `Replication/InterestGrid.cs` | the spatial hash |
| `Replication/NetReplication*.cs` | `NetReplication`: shared (`.cs`), host (`.Host.cs`), client (`.Client.cs`) |
| `Replication/NetInput.cs` | `NetInputBatch<T>`, `NetInputStream<T>` (prediction) |
| `../Core/Engine.Frame.cs` | `Engine.FrameBegin` / `Engine.FrameEnd` (raised by `Engine.OnUpdate` around the game's tick) |

## Using it

### Messages

A message is a struct (preferred: no allocation) or a class with a parameterless constructor that implements `INetMessage`.
`Read` calls the same reader methods in the same order as `Write`.

```csharp
public struct PriestMoved : INetMessage
{
    public int Player; public Vector3 Pos; public Quaternion Rot; public bool Crouch;
    public void Write(ref NetWriter w)
    {
        w.WriteVarUInt((uint)Player);
        w.WriteVector3(Pos, -512, 512, 18);      // 18 bits per axis over 1 024 m: ≤ 1.95 mm error
        w.WriteQuaternion(Rot);                  // smallest-three, 32 bits
        w.WriteBool(Crouch);                     // one bit (packs with the bits before it)
    }
    public void Read(ref NetReader r)
    {
        Player = (int)r.ReadVarUInt();
        Pos = r.ReadVector3(-512, 512, 18);
        Rot = r.ReadQuaternion();
        Crouch = r.ReadBool();
    }
}

public sealed class WorldState : INetMessage          // a class: read into one cached instance per session
{
    public byte[] Blob = Array.Empty<byte>(); public int Length;
    public void Write(ref NetWriter w) => w.WriteBytes(Blob.AsSpan(0, Length));
    public void Read(ref NetReader r) { var s = r.ReadBytes(8 << 20); Length = s.Length; /* copy or apply now: s is the packet */ }
}

var reg = new NetMessageRegistry()
    .Register<PriestMoved>(1, NetChannel.UnreliableSequenced)   // id, default channel
    .Register<WorldState>(2, NetChannel.ReliableOrdered)
    .RegisterRaw(100, "snapshot", NetChannel.Unreliable);       // a raw id: the body is written by the caller
```

Host and clients register the same table. Its contents (ids, type names, channels) go into the protocol hash with the
engine's net version, `ProtocolVersion`, `Mtu`, `ReliableWindow`, `MaxMessageSize` and the extra channels, so a client
from another build is refused with `WrongProtocol`. The registry is frozen when a session starts.

### Host and client

A session over `UdpTransport` is encrypted by default, so host and clients must be builds with the same `NetConfig.Encrypt`
([SECURITY.md](../SECURITY.md#multiplayer); `BDV_NET_PLAIN=1` on both sides to read the traffic while you debug).

```csharp
var cfg = new NetConfig { GameId = "malleus", GameVersion = "0.9", MaxPlayers = 4, SessionName = "Konrad's valley" };

// host (a listen server: the host plays, player 0)
var host = new NetSession(UdpTransport.Bind(7777), reg, cfg);
host.PlayerJoined += p => { if (!p.IsLocal) host.Send(p, world.Snapshot()); };     // a 4 MB WorldState is fine
host.PlayerLeft += (p, why) => RemovePriest(p);
host.On<PriestMoved>((NetPlayer from, ref PriestMoved m) => { if (m.Player == from.Id) host.SendToAll(in m, except: from); });
host.StartHost("Konrad");
host.AdvertiseOnLan();                                   // answer LAN discovery probes

// client
var client = new NetSession(UdpTransport.Bind(), reg, cfg);
client.Connected += () => Hud.Show("joined " + client.SessionName);
client.Disconnected += (why, text) => Menu.Show(why, text);   // WrongPassword, ServerFull, Kicked, HostClosed, Timeout …
client.On<WorldState>((NetPlayer from, ref WorldState w) => world.Apply(w));
client.Connect(NetAddress.Parse("192.168.1.20:7777"), "Matthias", password: null);

// every frame, main thread
session.Update();          // before the game's systems: receive, dispatch, events, keepalives, timeouts, then send
// … game code sends …
session.Flush();           // optional, at the end of the frame: this frame's messages leave now instead of next Update
```

- **Players.** `PlayerJoined` fires for every player, the local one included: on the host for itself at `StartHost` and for
  each client that joins; on a client for everyone already there (the host first, itself last) right after `Connected`, then
  for later joiners. Spawn code can therefore be the same on both sides. `Players` lists everyone (the local player
  included), `LocalPlayer`, `HostPlayer`. Ids: the host is 0, clients get increasing ids that are never reused within a session.
- **Sending (RPC helpers).** `Send(player, in msg)`: host → that client, anyone → the host player. `SendToAll(in msg,
  except:, includeLocal:)`: host → every client, serialized once. `SendToHost(in msg)`: client → host; on the host it runs
  the host's own handler (sender = the host player), so a "client → host" call needs no special case on the listen server.
  A message to the local player is dispatched at once, through the same `Write`/`Read`. `channel:` overrides the default.
  `SendRaw` / `SendRawToAll` / `SendRawToHost` with `OnRaw(id, (NetPlayer from, ref NetReader r) => …)` carry bodies written
  by the caller (the replication layer's snapshots). Every send returns false (or a recipient count) instead of throwing
  when the target can't be reached or the message is too large for its channel.
- **Handlers** (`On<T>`, several per type, `Off<T>`) run on the main thread inside `Update`. A message whose `Read` fails is
  dropped and counted (`NetStats.Malformed`). A handler that throws is caught and reported (`HandlerError`, else stderr), so
  one bad message never stalls a reliable stream.
- **Joining.** `ApproveJoin = req => refusalTextOrNull` adds a game rule after the built-in checks (game id, protocol hash,
  version, password, capacity). Refusals arrive on the client as `Disconnected(reason, text)`. A client restarted on the same
  address (a new random connection salt) replaces its old connection (`PlayerLeft(…, Replaced)`).
- **Leaving.** `client.Disconnect()` (the host sees `Left` at once), `host.Kick(player, "text")` (`Kicked` + text),
  `host.Disconnect()` (`HostClosed` for everyone), silence for `TimeoutSeconds` (`Timeout` on both sides), no answer to the
  join for `HandshakeTimeoutSeconds` (`HandshakeTimeout`). A disconnect is sent three times and is not acknowledged; reliable
  data still queued is dropped (send the farewell in the kick text, or flush and wait before disconnecting).
- **Time.** `HostTime` is the host's session clock (seconds since `StartHost`). A client estimates it from ping / pong (every
  `PingInterval`, both directions; the lowest-RTT sample of the last 16, smoothed, snapping on a jump > 250 ms):
  `ClockSynced`, `ClockOffset`. `HostTick = floor(HostTime × TickRate)`; a client gets the host's `TickRate` in the Welcome.
  Tests on simulated time set `session.Clock` (seconds) before starting.

### LAN discovery

```csharp
var lan = new LanDiscovery("malleus");          // the game id hosts must match; DefaultPort 47 777
lan.Probe();                                    // every up IPv4 interface's broadcast + 255.255.255.255 + 127.0.0.1
// every frame while the browser is open (re-probe every second or two):
lan.Update();
foreach (var h in lan.Hosts) Row(h.SessionName, h.HostPlayer, h.Players, h.MaxPlayers, h.HasPassword, h.PingMs);
client.Connect(lan.Hosts[0].Address, "Matthias");
```

The host answers with its session name, host player, players / max, game port, game version and whether it has a password.
Several hosts on one machine can share the discovery port (SO_REUSEADDR/SO_REUSEPORT): a broadcast reaches all of them.

### Transports

```csharp
var udp = UdpTransport.Bind(7777);                         // IPv4 any; UdpTransport.Bind(7777, ipv6: true) = dual-mode
var net = new LoopbackNetwork();                           // in-process: tests, two instances in one process
var a = net.CreateEndpoint();
var sim = new NetSim(net.CreateEndpoint(), seed: 1) { LatencyMs = 60, JitterMs = 20, Loss = 0.05 };   // any ITransport
sim.Set(latencyMs: 40, jitterMs: 25, loss: 0.2, duplicate: 0.1, reorder: 0.1);                      // settable any time
var msg = net.CreateMessageEndpoint(maxMessage: 16 * 1024); // an IMessageTransport (reliable itself), the Steam shape
```

The caller owns a transport (the session never disposes it; `NetSim.Dispose` disposes the wrapped one).

**Plugging in a reliable message transport (Steam, `BdvEngine.Steam`).** Implement `IMessageTransport`: `Connect(host)`,
`Send(to, delivery, channel, bytes)` (map `NetDelivery` to the transport's send flags and the channel to a lane),
`TryReceive`, `TryPollEvent` (report `Disconnected` when the transport loses a peer), `Disconnect(peer)` (with linger),
`Flush()` (end of frame), `TryGetStats` (fill `NetStats` from the transport's own RTT / loss / rates), `MaxMessageSize`.
Addresses are `NetAddress.FromId(steamId)`. The session then skips the channel layer: no acks, no resends, no packet
headers; a reliable message larger than `MaxMessageSize` is split into parts (the transport keeps them in order), and
sequenced channels get a 2-byte sequence number. The handshake, players, RPC and clock sync are the same.
`LoopbackMessageTransport` is the test double the gate drives.

## Threading rules

- **Main thread only:** `NetSession` (every method, event and handler), `NetConnection`, `NetPlayer`, links, channels,
  `NetSim`, the loopback transports, `LanDiscovery`, `LanResponder`.
- **`UdpTransport`:** one background thread per socket (`bdv-net-udp`) waits in `poll` (100 ms, so `Dispose` is prompt),
  receives with the allocation-free `ReceiveFrom(Span, SocketFlags, SocketAddress)` straight into a pooled buffer, and
  publishes it through a single-producer / single-consumer lock-free queue. Buffers go back to the socket thread through a
  second SPSC ring, so the buffers that exist are the high-water mark of datagrams waiting (`BuffersAllocated`), not the
  queue's capacity (4 096). A full queue drops (counted in `DatagramsDropped`). The socket thread touches nothing else.
- **Sends** happen on the main thread: messages are queued during the frame and batched into packets per connection by
  `Update` (at its end) or `Flush`. A UDP send never blocks the frame in practice (1 MB socket send buffer; an error is
  counted in `SendErrors`, not thrown). Discovery sockets are non-blocking and polled.
- **Frame points:** `Update()` before the game's systems (drain → dispatch → events → timers → flush), optionally
  `Flush()` at the end of the frame. Nothing in the layer blocks or sleeps.

## The wire

Raw-datagram transports (UDP, loopback, NetSim), little-endian:

```
packet  u8 kind (0xB0 data, 0xB1 with acks, |0x02 late acks) · u32 salt · u16 seq · u16 ack · u32 ack bits   13 B
        [late acks: u8 n · n × u16 seq]
        frames…
frame   u8 channel | 0x20 fragment · [u16 msg seq: every channel but Unreliable] · [var index · var count: fragment]
        · var length · bytes
close   u8 kind (0xB4 refused, 0xB5 disconnect) · u32 salt · u8 reason · string text                         sent 3×
message var id (0..15 system: Hello, Welcome, Joined, Left, Ping, Pong, Reject, Disconnect; game ids from 16) · body
```

- **Salt:** the client's random connection id. Packets with another salt are ignored (a stale connection, a blind spoofer);
  a fresh Hello from a known address with a new salt replaces the old connection.
- **Acks:** a packet is acknowledged by the peer's next packets: `ack` = its newest received sequence, bit i = newest − 1 − i.
  The receiver sends an ack-only packet at the end of any frame in which it received data, and at once after every 8 data
  packets of one drain. Every received data packet is reported in at least two sent packets: through the 32-bit field while it
  still covers it, otherwise in the **late-ack block** (reordering and jitter at high packet rates push packets more than 32
  behind the newest; without the block they were never acknowledged and were resent for nothing: the gate's bad link
  needed 6 590 resends before, 1 000 after). The second report goes in a later frame than the first.
- **Reliability:** each reliable channel keeps its queued messages in a byte FIFO (`[length][bytes]`) and a window of
  `ReliableWindow` (1 024) in-flight fragments that reference the FIFO (no copy until a fragment goes into a packet). A sent
  packet records which fragments it carried; an ack marks them delivered and slides the window. A fragment is sent again
  when its RTO expires: RTO = SRTT + 4 RTTVAR (RFC 6298; 40 ms … 1 s, 250 ms before the first sample), ×1, ×1.5, ×2 … per
  attempt (a gentle back-off: a game wants the tail short, and the bandwidth cap bounds the cost).
- **Ordering:** ReliableOrdered delivers in sequence (out-of-order fragments wait in window slots, buffers from a pool);
  ReliableUnordered delivers on first arrival (a received-bit window filters duplicates); UnreliableSequenced drops anything
  older than the newest delivered; packet-level duplicates are dropped by the receive history (1 024 sequences).
- **Fragmentation:** a reliable message larger than `FragmentSize` (MTU − 32 = 1 168 B) becomes consecutive fragments
  (index, count). Ordered ones are appended in order; unordered ones land at index × FragmentSize in a reassembly buffer
  (ArrayPool) and are delivered when the last one is in. Up to `MaxMessageSize` (8 MB by default; a receiver refuses
  fragment counts beyond it). Unreliable messages must fit one packet (`MaxUnreliableSize` = 1 168 B; larger ones are
  refused at send and counted in `Oversize`): the replication layer splits snapshots into packet-sized messages.
- **Validation:** a packet is parsed completely before anything in it is used; a malformed one is dropped whole, counted
  and not acknowledged (its reliable frames come again). A reliable stream that cannot be continued (inconsistent
  fragments) closes the connection with `Malformed`. Nothing on the receive path throws.
- **Bandwidth cap:** a token bucket per connection (`BandwidthLimit`, 4 MB/s by default, 50 ms burst; 0 = none). Reliable
  data waits for tokens; unreliable messages that do not fit this frame's budget are dropped (`UnreliableDropped`); ack-only
  packets always go. A game can watch `NetConnection.ReliablePendingBytes` to hold back bulk sends.
- **Stats** (`NetConnection.Stats`, `NetPlayer.Stats`): RTT (smoothed), jitter (RTTVAR), min RTT, RTO, loss over the last
  second (a data packet unacknowledged after max(0.5 s, 2 × RTO)), bytes / packets in and out per second, resends (total and
  per second), duplicates, stale and malformed packets, sequenced drops, unreliable drops, reliable bytes pending.

## Measured (`tools/check_net.cs`, Apple M4, 2026-11-11)

| | |
|---|---|
| allocation per message, loopback, 2 × 10 000 messages on all four channels | **0 B** (process-wide) |
| allocation per message, real UDP sockets (receive threads included), 2 × 10 000 | **0 B** |
| ReliableOrdered, 20 % loss, 10 % dup, 10 % reorder, 40 ± 25 ms, 2 000 each way (286 fragmented) | exactly once, in order; 5.0 s simulated; ~1 000 resends per direction |
| ReliableUnordered, same link | exactly once; 1 682 of 2 000 arrived after a later one |
| UnreliableSequenced, 20 % reorder, 40 ms jitter | 0 older-after-newer (438 late ones dropped) |
| 2 MB under 10 % loss (1 796 fragments) | intact in 1.2 s simulated (1.7 MB/s; cap 4 MB/s); 4 MB clean: 1.0 s (the cap) |
| UDP on localhost at 60 fps (two sockets, one process) | join 36 ms; RTT 36 ms (two frames of ack delay); 1 MB in 0.86 s |
| clock sync (client estimate vs true host time, other clock origin) | error 0.01–0.4 ms |
| quaternion smallest-three, 32 bits / 50 bits | worst 0.215° (mean 0.08°) / 0.053° |
| Vector3, 18 bits per axis over 1 024 m | worst 1.953 mm (= the bound), 6.75 B each |
| timeouts (1 s) | both sides after 0.9 s of silence; leave seen by the host in 17 ms |
| fuzz: 29 000 garbage / mutated datagrams (valid salts) at a host and a client | 0 exceptions; dropped and counted |
| LAN discovery on localhost | answer in ~1 ms, joined through the listed address |

The RTT includes up to one frame of ack delay on each side (the receiver acks in its next Update); on one machine with both
sessions updated back to back it measures two frames.

## What the engine already gives the next layers
- **Jobs** (`Jobs.For`, allocation-free): builds the snapshots for every client in parallel, and runs the interest-grid queries.
- **SIMD:** quantising positions and rotations in batches (`System.Numerics.Vector`) — `NetQuant` is the scalar reference.
- **The SimObject / component model:** `NetIdentity` is an ordinary component. `INetState` is implemented by components and behaviours. Spawning on clients goes by prefab/kind key, the way `World.Instantiate` loads prefabs.
- **SceneSerializer / Save:** the state blob a joining client receives (and, for MALLEUS, the game's own save JSON).
- **MessageBus / game `Actions` and `EV`:** the bridge forwards marked actions from a client to the host and replicates marked events.
- **DevPanel:** a "Net" tab with RTT, loss, kbps per peer, the simulator sliders (latency, jitter, loss, duplication) and the replicated object counts.
- **Offscreen mode:** two local instances (host and client) in tests and gates. The headless server later builds on it, with a null renderer.

## Open (this layer)
- **[wyrdmark-netzones] 2026-11-26:** encryption, authentication and the anti-spoof cookie for the UDP path are
  `SecureTransport` (docs/native/netzones.md §5); owner changes without a respawn are `TransferAuthority` (§2).
- **Security (before SecureTransport):** the salt stops blind spoofing of an established connection but there is no handshake cookie (a spoofed Hello
  costs the host one short-lived connection object) and no encryption or authentication of packets (Steam provides both;
  the UDP path is for LAN and tests). The password is sent as SHA-256(game id + password), not in clear, but a captured hash
  can be replayed.
- **Congestion control:** a fixed bandwidth cap, no adaptation to a link that is slower than the cap (resends fill it).
- **Linger on disconnect:** queued reliable data is dropped when a connection closes.
- **RTT ack delay:** the RTT includes the receiver's frame delay; an "ack delay" field (QUIC-style) would give the network RTT.
- **Engine loop:** wired since phase 2 (`AttachToEngine`, `Engine.FrameBegin` / `FrameEnd`); the Net dev tab is `NetDebugTab`.
- **IPv6** works through `Bind(ipv6: true)` (dual-mode) but the gate only runs IPv4.

## Replication

### Model

- **`NetIdentity`** (an `IComponent`) makes a `SimObject` replicated. It holds:
  - a net id the host assigns (never reused);
  - a **kind** key;
  - the owner (`NetPlayer.Id`, or −1 for the world);
  - the **authority**: `Host`, or `Owner` (the owning client captures the state, the host validates it);
  - `Predicted` (host authority, the owner predicts);
  - relevancy overrides: radius, always-relevant, priority.
- **Its state** is every `INetState` among the object's components, then behaviours, in order, taken when it spawns.
- **`INetState`** is a fixed list of quantized 32-bit words (`NetLayout`: bits per word, short-delta bits per word):
  - `Capture(Span<uint>)` runs on the authority;
  - `Apply(ReadOnlySpan<uint>, hostTime, snap)` runs on the others;
  - `INetPresented.Present(renderTime)` smooths it every frame.
  - A component never writes delta code itself. The layer diffs the words against the baseline each client acknowledged
    (`NetDelta`), so `Write(ref NetWriter, baseline)` and `Read(ref NetReader, baseline)` are generic and live in the layer.
- **`NetStateComponent`** makes a state one line per field:

```csharp
public sealed class DoorNet : NetStateComponent
{
    public readonly NetBool Open = new();
    public readonly NetFloat Angle = new(0, MathF.Tau, 10, deltaBits: 4);
    public readonly NetEnum<LockKind> Lock = new();
    public DoorNet() => Fields(Open, Angle, Lock);
    protected override void OnApplied() => door.SetOpen(Open.Value, Angle.Value);   // remote peers react
}
```

- **Built-in states:**
  - **`NetTransformState(range = 1024, positionBits = 18, rotation: Full | Yaw | None, velocity: bool)`:**
    - position at 7.8 mm steps over ±1 024 m, with 10-bit short deltas;
    - rotation as smallest-three in 32 bits, or yaw only in 12 bits;
    - velocity at ±32 m/s, 12 bits, signed with an exact zero (a stopped object does not drift while extrapolated).
  - **`NetAnimState`:** clip (8 bits), phase (8), speed (7), flags (8).

### API

```csharp
NetReplication.RegisterMessages(registry);                     // host and clients, before the session starts (ids 8176…)
var repl = new NetReplication(session) { TickRate = 20, BytesPerSecondPerClient = 64 * 1024, SpawnRoot = world.Scene.Root };
repl.RegisterKind("villager", (in NetSpawnInfo i) => Villagers.MakeRemote(i), radius: 150);
repl.RegisterKind("priest", (in NetSpawnInfo i) => Priests.Make(i), alwaysRelevant: true, priority: 4);
repl.RegisterKind("clock", (in NetSpawnInfo i) => Clock.Make(), alwaysRelevant: true);
repl.AttachToEngine();      // session Update at frame start; replication Update + session Flush at frame end

// host
var v = new SimObject(world.NextId(), "villager");
v.AddComponent(new NetTransformState(rotation: NetTransformState.RotationMode.Yaw, velocity: true));
v.AddComponent(new NetAnimState());
repl.Spawn(v, "villager");                                    // replicated to every client it is relevant to
session.PlayerJoined += p => { if (!p.IsLocal) repl.Spawn(MakePriest(p), "priest", owner: p, authority: NetAuthority.Owner); };
repl.ValidateOwned = (in NetOwnedUpdate u) => Vector3.Distance(u.CurrentPosition, u.ProposedPosition) <= 8f * (float)u.Dt + 1f;
repl.Despawn(v);                                               // or unload it

// client
repl.Spawned += id => { if (id.IsLocallyOwned) Player.Bind(id.Owner); };   // my priest: I move it, the layer sends it
repl.Corrected += id => Player.OnTeleportedBack();
```

- **Spawn and despawn** follow relevancy:
  - an object entering a client's relevant set is spawned there by a reliable-ordered message (kind, owner, flags, the full
    state); the client builds it with the kind's factory, which must build the same states in the same order;
  - one leaving is despawned (the kind's despawn action, by default detach + unload).
  - `Spawned`, `Despawned`, `Find(netId)`, `IsRelevantTo(id, player)`, `ClientObjects`, `SetOwner`.
- **Join in progress:** the next tick spawns the new client's relevant set by itself. A game that packs the live set into its
  own join message calls `repl.WriteLiveSet(player, ref writer)` on the host and `repl.ReadLiveSet(ref reader)` on the client:
  - send that message on `ReliableOrdered`, the same channel as the replication's spawns;
  - create the `NetReplication` before subscribing the `PlayerJoined` handler that writes it.
- **Relevancy:**
  - the host rebuilds a spatial hash on (x, z) every tick (`InterestGrid`, 32 m cells);
  - a client sees the objects within their kind's radius of its focus (default: its first owned object; else `FocusOf`, else
    the origin), plus always-relevant objects and its own objects;
  - an object leaves only beyond radius × `RelevancyHysteresis` (1.15).
- **Snapshots and budget:**
  - At `TickRate` (20 Hz), for each client, every relevant object whose state differs from the client's acknowledged baseline
    gains priority: kind priority × object priority / (1 + 4 (d/r)²) per tick.
  - Objects sent and still in flight wait for their ack (1.5 × RTT) instead of being sent again.
  - The candidates go highest priority first while the client's credit lasts. The credit refills by
    `BytesPerSecondPerClient` / `TickRate`, capped at two ticks, and spawn bytes count against it too.
  - The selected entries are sorted by net id and written into packet-sized unreliable parts (`MaxUnreliableSize`: they are
    never fragmented).
  - Unchanged objects cost nothing, and a quiet world sends nothing.
- **Baselines:**
  - **Host:** keeps, per client and object, a ring of the last 16 states sent. A part's acknowledgement promotes the newest
    acked state to the baseline.
    - Raw-datagram transports: the **packet-acknowledged hook**: the parts are tracked messages (`SendRawTracked`), and
      `INetDeliveryListener.OnDelivered` fires when the packet that carried one is acked.
    - Message transports (Steam): an **explicit ack** in the client's ack message, carrying the newest part sequence and a
      64-bit history.
  - **Client:** keeps the last 16 states it received per object, and only newer ones, so the host's baseline is always
    among them.
  - **Nacks:** a delta whose baseline the client lacks is skipped and nacked, and the next send is full. A part the client
    cannot parse is nacked whole.
  - **Spawn ordering:** snapshots skip an object until the client has acknowledged applying its spawn (the spawn tick in the
    ack message), so a snapshot never references an object the client does not have.
- **Client side:**
  - received states are applied at the host's capture time (tick time plus an offset in the part);
  - `NetTransformState` renders `InterpolationDelay` (100 ms) behind the synced `HostTime`;
  - it extrapolates past the newest state (with its velocity, else the last two samples) for up to `MaxExtrapolation`
    (0.25 s);
  - it snaps when a new state is more than `SnapDistance` (4 m) from where the object was heading.
- **Owned objects (client-authoritative, the co-op default):**
  - the owner captures its objects at the tick rate and sends them (`UnreliableSequenced`);
  - the host runs `ValidateOwned` (`NetOwnedUpdate`: proposed and current words and positions, dt). Accepted states become
    the host's and are interpolated there and replicated to the others;
  - a veto keeps the host's state and sends it back to the owner as a correction (`Corrected`; at most one per 0.25 s);
  - owners never get their own objects in snapshots.
- **Prediction (host authority):**
  - `NetInputStream<T>` numbers the client's inputs and sends the last 3 with each new one;
  - the host processes them in order (`Process`), and `Bind(repl)` echoes the last processed one in that client's snapshots;
  - a `Predicted` object the client owns is not interpolated: `repl.Reconcile(obj, words, inputAck)` gets the host's state,
    resets to it and replays `PendingCount` / `Pending(i)`.
  - MALLEUS starts client-authoritative; the gate drives the predicted path end to end.
- **Engine wiring:**
  - `Engine.FrameBegin` / `Engine.FrameEnd` (`Core/Engine.Frame.cs`) are raised by `Engine.OnUpdate` around the game's tick,
    also while paused and in the editor;
  - `NetSession.AttachToEngine()` runs `Update` at the start and `EndOfFrame` then `Flush` at the end;
  - `NetReplication.AttachToEngine()` adds its `Update` to `EndOfFrame`.
- **Dev tab** (`NetDebugTab`):
  - **contents:** role, state and players; per peer RTT, jitter, loss, kbps in/out, resends and queued KB; replication
    objects, build ms and, per client, relevant, sent/tick, waiting, snapshot KB/s, spawns and nacks; the NetSim sliders
    (latency, jitter, loss, duplicate, reorder) when the session's transport is a NetSim;
  - **hosts:** `NetDebugTab.CreatePanel(...)` gives the engine's ImGui `UIPanel`. MALLEUS's dev panel lives in the game, so it
    hosts the tab through a 6-line `INetDebugSink` adapter (shown on `NetDebugTab`); that adapter is game code, not added yet.

### Threading

- **Main thread:** everything except one part of the snapshot build:
  - capture, the grid, focus, input acks and budgets run serially;
  - then each client's relevancy, priorities, selection and encoding run as **one job per client**:
    `Jobs.For(clients × 64, 64, …)`, behind a `JobSite` (`BuildMode = Adaptive`: parallel while it pays);
  - the jobs touch only that client's view arrays and pools and read the shared object table;
  - the sends are serial again.
- **`BuildMode`:**
  - `Serial` / `Parallel` force a mode;
  - the gate checks that the parallel build sends byte-identical snapshots;
  - at 4 clients × ~800 objects a client's build costs 0.11 ms, so on this machine the adaptive site stays serial;
  - at 8 clients the parallel build takes 0.41 ms against 1.09 ms serial.

### The wire (replication)

```
spawn (ReliableOrdered)   var tick · var count · entries: 0 · var netId  (despawn)
                                                    1 · var netId · string kind · var owner+1 · u8 flags · var words · bytes
snapshot part (Unreliable) u8 0 · var tick · u16 part seq · u16 capture offset (0.1 ms) · var input ack · u16 count ·
                          bit-packed entries: bitvar4(netId − previous) · bitvar3(age: 0 = full, else tick − baseline tick) ·
                          [wyrdmark-netzones] bit relayed · [8 bits: capture age behind the part time, 2 ms units] ·
                          per word: 0 = same | 1 0 zigzag(delta) in short bits | 1 1 value   (words without short bits: 1 value)
ack (client, Unreliable)  var spawn tick + 1 · u8 has parts · [u16 newest part · u64 history]   (parts: message transports)
nack (ReliableUnordered)  var n · netIds · var m · u16 part seqs
owned (UnreliableSequenced) var tick · u16 offset · var n · (var netId · full words)…
correction (ReliableOrdered) var netId · var tick · full words
```

### Measured (`tools/check_net_replication.cs`, Apple M4, simulated time, clients behind NetSim: 10 % loss, 50 ± 10 ms each way)

| | |
|---|---|
| 2 000 moving objects (circles at 2–6 m/s, full rotation and velocity, a quarter animated), 4 clients, radius 450 m | 787–863 relevant objects per client; join spawns them in 1.15 s |
| snapshot bytes per client (budget 64 KB/s) | 63.9–64.0 KB/s, 284 objects per tick per client, 526 waiting; wire into each client 55–60 KB/s (after the loss) |
| interpolation error while moving, against the host's position at the render time | mean 2.9 cm, p95 7.0 cm (58 000 samples) |
| after the objects stop | every client converges in 0.55 s: worst position error 6.51 mm (bound 6.87 mm), rotation 0.16°, anim fields exact |
| full sends / nacks during the run | 0 / 0 |
| allocation, steady state (host + 4 clients, sessions, NetSim, 2 000 objects moving, 113 000 entries) | **0 B over 300 frames** |
| relevancy: focus moved 900 m | 791 despawned, 475 spawned; host views exactly follow radius and hysteresis |
| join in progress (fifth client) | its 912-object relevant set, converged, 0.33 s after connecting; live set through a join message: 300 of 300 |
| owned avatar, client → host → others | host copy 2.6 mm off, others 0.0 mm off the host's; the others trail by ≤ 1.2 m while it walks (delay + RTT) |
| veto (a 200 m teleport) | 3 proposals vetoed, 1 correction; the owner is back on the host's copy; nobody else moved |
| prediction (181 inputs, 10 % loss) | all acknowledged; 56 reconciles, largest correction 7.6 mm; final error 4.4 mm |
| message transport (the Steam shape, explicit acks), 500 objects, 2 clients | converged (6.6 mm); 24 150 entries sent, 0 full |
| build: 8 clients × 2 000 objects | 1.09 ms serial, 0.41 ms parallel, identical bytes |

### Open (replication)

- **The MALLEUS side:** the kinds and factories (villagers, animals, crows, doors, priests), the priest validator, the dev
  tab adapter and the engine attachment are game work for the next phase.
- **Owner changes:** ([wyrdmark-netzones] `TransferAuthority` moves the simulating peer with no respawn, netzones.md §2.)
  `SetOwner` respawns the object under a new net id, which costs a respawn on every client. The respawn
  carries the state as it stands at the call (2026-11-12: it captures first, so a host that writes its last word and hands
  the object over in the same frame is not answered with the previous tick's state; gate "hand-over", which fails without it).
  MALLEUS hands demons over this way (Examples/Malleus/Net/CoopThreats.cs).
- **Height:** the interest grid ignores height (fine for a valley; a tall level would want 3-D cells).
- **Delta coding:** words are diffed against one baseline. There is no extrapolated-delta coding (predicting from velocity)
  and no entropy coding: a moving object costs about 12 bytes per update.
- **Variable-size state** (inventories, lists) goes through reliable messages, not `INetState`.
- **No priority starvation guard** beyond the accumulator (a far object under constant change still waits behind near ones),
  and no per-kind send-rate cap.
- **Engine hooks:** the hook pair is raised by `Engine.OnUpdate`. A game that runs its own loop without `Engine` calls
  `NetSession.Update` / `NetReplication.Update` / `Flush` itself.
- **Steam:** the Steam transport is untested with replication (it needs two machines). `LoopbackMessageTransport` stands in
  for it in the gate.

## Steam
- **Binding:** Steamworks.NET (MIT). The native `steam_api64.dll` and `libsteam_api.dylib` ship next to the game. The binding needs the user's approval to download.
- **AppID:** 480 (Spacewar) for development. The game's own AppID comes at release.
- **Matchmaking:** lobbies for "host / join a friend" (invites, the overlay's join).
- **Transport:** Steam Networking Sockets: P2P with the relay (no port forwarding), as an `IMessageTransport` in the assembly `BdvEngine.Steam`. Channels map to its send flags and lanes; Steam callbacks are pumped on the main thread from `TryReceive` / `TryPollEvent`.
- **Testing:** one Steam user per machine, so local two-instance tests use the UDP transport. Steam play needs two machines and accounts.

## MALLEUS co-op on top (phases)
1. **Lobby and join.** The host creates a Steam lobby; friends join. The joiner gets the world seed and the save state, generates the valley, and applies the state.
2. **Players.** Each priest is a people body in the exorcist outfit, with held item, light, animations and a name. Movement is client-authoritative (co-op) with host validation, and is interpolated for the others.
3. **The shared world.** The host owns and replicates the clock and weather, and the doors, candles, church and chapels (action forwarding). Villagers, animals and crows are replicated through the interest grid. World items are dropped and picked up via the host.
4. **Personal dread.** Each player keeps their own Dread, hallucinations and nightmares. The host's demons choose a victim (often the one alone) and send targeted haunting events. Physical events are real for everyone.
5. **Saves.** The host saves the world. Each priest's profile is kept by SteamID.


## Steam (BdvEngine.Steam), 2026-11-11
- **Location:** `src/BdvEngine.Steam`, a separate assembly; a game references it to play over Steam. The natives are in `natives/steamworks/2024.8.0`; the README there has the sources, the SHA-256s and the Apple Silicon patch of the wrapper.
- **`SteamHost`:**
  - `Init(appId = 480)`; false means no Steam, and LAN and direct IP still work.
  - `Pump()` once a frame, and `Shutdown()`.
  - `Me` and `Name` give the local player's Steam id and name.
- **`SteamLobby`:**
  - `Create(max, gameKey, friendsOnly)`, `Join`, `Find`, `Leave`.
  - `Set` / `Get` for lobby data, `Members()`, `InviteDialog()`.
  - Events: `Entered`, `MemberChanged`, and `JoinRequested` (from the overlay's "Join game" or an invite).
- **`SteamTransport : IMessageTransport`:**
  - Steam Networking Sockets: P2P to a Steam id through Valve's relay, on virtual port 7. The host accepts every connection; the session's handshake decides who stays.
  - The channel goes in byte 0. Reliable deliveries use Steam's reliable sends; unreliable ones use its no-delay sends.
  - Messages up to 256 KB; the session splits larger ones. No allocation per message.
- **The flow for a game:**
  1. `SteamHost.Init`.
  2. The host: `lobby.Create(4, "malleus/<version>")`, then `new NetSession(new SteamTransport(true), …).StartHost(name)`.
  3. A friend: `JoinRequested`, then `lobby.Join`, then `Entered`, then `new NetSession(new SteamTransport(false), …).Connect(NetAddress.FromId(lobby.Owner), name)`.
- **Checks:** `tools/check_steam.cs` covers start-up, the player, a lobby round trip and the transport's listen socket; it needs Steam running. A full session over Steam needs two machines, because only one Steam user can run per machine.
