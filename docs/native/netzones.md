# Open-world multiplayer: zones, hand-overs, records, security, lag compensation (`[wyrdmark-netzones]`)

Engine package E8 of the WYRDMARK port (wave 2, 2026-11-26). It grows `BdvEngine.Net` (docs/native/net.md: transports,
session, replication) into what a 10-player, 10 km open world needs. Everything here is in **BdvEngine.Core** (no GPU: the
dedicated server runs all of it); only the dev-tab rows are in BdvEngine.

| Piece | File (BdvEngine.Core `Net/`) | What |
|---|---|---|
| `NetZones` | `Zones/NetZones.cs` | 64 m zones, each simulated by one peer (the nearest client that has it, sticky with a margin and a delay; else the host); interest = the zones a client subscribed, tied to its `WorldStreamer` |
| hand-over | `Replication/NetReplication.Authority.cs` | `TransferAuthority`: an object's authority moves between peers with no despawn / respawn, its state, its simulation blob (`INetHandoverState`) and the inputs the old authority never processed; visual smoothing; `SendInput` (exactly-once entity inputs); `ReleaseAuthorities` |
| `NetRecords` + sections | `Records/NetRecords.cs`, `Records/NetSections.cs` | the replicated record store: host-ordered, validated ops per zone; optimistic apply on the submitter; full / delta zone resyncs; ChunkStore persistence with the same bytes; `NetKeyedSection`, `NetBitSection`, `NetTerrainSection` (+ `NetTerrainMirror`) |
| `SecureTransport` | `Secure/SecureTransport.cs` | encryption and an anti-spoof handshake cookie for the raw-datagram path: ECDH P-256 + ECDSA identity (pinnable) + AES-256-GCM, replay window |
| `NetHitHistory` | `Lag/NetHitHistory.cs` | lag compensation: pose history at the authority's capture times; rays, swept spheres, capsules, melee arcs at a past time |
| budgets | `NetReplication` (`ClientBudget`, `ChargeBandwidth`, `OwnedBytesPerSecond`), `NetRecords` (`ResyncBytesPerSecond`, `ResyncBacklog`) | one byte budget per client shared by the streams, by priority |

Gate: `dotnet run -c Release tools/check_netzones.cs` (CPU only). Dev tab: `NetDebugTab.Build(sink, session, repl, zones, records)`
adds Zones, Records, Authority and Security rows.

## 0. Setup (every peer, same order)

```csharp
var reg = new NetMessageRegistry();
NetReplication.RegisterMessages(reg); NetZones.RegisterMessages(reg); NetRecords.RegisterMessages(reg);   // engine ids 8176…8185
// + the game's messages

// server (dedicated): encrypted UDP, its identity kept in a file so clients can pin it
var udp = UdpTransport.Bind(27060);
var sec = new SecureTransport(udp, new NetSecurity { Identity = NetSecurity.LoadOrCreateIdentity(Path.Combine(data, "server.key")) }, isServer: true);
var session = new NetSession(sec, reg, cfg);                       // cfg.MaxPlayers = 10 …
// client: new SecureTransport(UdpTransport.Bind(), new NetSecurity { ExpectedServerFingerprint = pinnedOrNull }, isServer: false)

var repl = new NetReplication(session) { HitHistory = new NetHitHistory() };
repl.RegisterKind("boar", MakeBoar, radius: 2000, zoneGoverned: true, hitShapes: new[] { NetHitShape.Character(1.1f, 0.5f) });
repl.RegisterKind("player", MakePlayer, radius: 2000, priority: 4, hitShapes: new[] { NetHitShape.Character(1.8f, 0.4f) });
var zones = new NetZones(repl, zoneSize: 64);                       // sets repl.Interest
var records = new NetRecords(session, zones);                       // sets zones.CanOwn (own only zones whose records you have)
records.Define("pieces", () => new NetKeyedSection());
records.Define("containers", () => new NetKeyedSection());
records.Define("veg.removed", () => new NetBitSection());
records.Define("terrain.edit", () => new NetTerrainSection());
repl.AttachToEngine();                                              // zones + records run at the session's end of frame too
// host: records.Bind(chunkStore) — zones load lazily, records.SaveTo() before store.SaveAsync()
// client: streamer.Add(zones.CreateInterestLayer(radius: 192)); new NetTerrainMirror(records, "terrain.edit", terrainData)
```

## 1. Zone authority (`NetZones`)

- **Zones** are square and world-aligned (`ZoneSize`, 64 m for WYRDMARK = `Zones.Size` in Wyrdmark.Sim), keys
  `NetZones.Key(zx, zz)` = `StreamChunk.Pack`. The **owner** of a zone simulates what is in it: creatures (zone-governed
  objects), spawners, station ticks, raids — the game gates its world timers on `zones.IsAuthority(x, z)`.
- **Who owns** (host, every `EvaluateInterval` = 0.25 s): a client is eligible for a zone when it subscribed it, its
  records are synced (`CanOwn`, set by NetRecords) and its focus (its avatar) is within `OwnRadius` (96 m) of the zone
  centre. The nearest eligible client owns it; the current owner keeps it out to `OwnRadius × (1 + OwnHysteresis)` until a
  challenger is nearer by `HandoverMargin` (24 m) for `HandoverDelay` (1.5 s) — no flapping when two players stand
  together. No eligible client: the host (a dedicated server simulates the zones nobody is near; with `HostFocus` set, a
  listen-server host competes like a client). Owner changes go to every client (`OwnerChanged`, `OwnerOf`, `ClientOwnedZones`).
- **Objects** of a `zoneGoverned` kind follow their zone: every pass places each one in its zone (it leaves a zone only
  `BorderMargin` = 3 m past the border) and hands it to that zone's owner (`TransferAuthority`). A spawned one goes to its
  zone's owner at once. A client that leaves (or times out) gives its objects to the host, which hands them on.
- WYRDMARK in TS gives a zone to "the first client that activated it"; native gives it to the *nearest* one that has its
  data, so the simulating peer is the one with the best view of the creatures (and the lowest latency to the players there).

## 2. Hand-over without a respawn (`NetReplication.TransferAuthority`)

`SetOwner` (net.md) respawns an object under a new net id. `TransferAuthority(id, to)` keeps the id and every client's
object; only the simulating peer changes:

```
host decides        → old authority: Release(netId)                   (a client; the host releases itself at once)
old authority       → stops, captures its state + WriteHandover blob → Released(state, blob, capture time) → host
host                → state into its copy, the inputs the old one never got (§2.2) → Grant(state, blob, inputs) → new authority
                    → Owner(netId, new owner) to everyone else that has the object; the old authority receives snapshots again
new authority       → applies the state, ReadHandover(blob, captureTime), AuthorityChanged(id, true) (catch up here), the inputs
```

- **No duplicate authority, ever**: the old one stops before it answers; the new one starts only on the grant. Between
  the two (≈ 1.5 RTT) nobody simulates the object: observers extrapolate it (velocity, ≤ 0.25 s); the new authority can
  catch up the gap from `captureTime` (the gate's creatures do: their exact deterministic path continues).
- **No pop**: `NetTransformState` turns every jump the hand-over causes — the old owner falling back to the interpolated
  past, the new owner jumping to the newest state and catching up — into a `VisualOffset` / `VisualRotationOffset` that
  decays over `SmoothingTime` (0.3 s), never faster than `SmoothingMaxSpeed` (6 m/s) on top of the object's own motion.
  Views draw `VisualPosition` / `VisualRotation`, or set `ts.Visual` (a child node carrying the offset). What the game does
  inside `AuthorityChanged(id, true)` (a catch-up) is part of the smoothed jump. `BeginVisualJump` / `EndVisualJump` smooth
  any other jump (a teleport you want to slide).
- **A vanished authority** (timeout, crash, no answer within `HandoverTimeout` = 2 s): the host grants from the last state it
  received, `forced: true` (the blob is empty; `ReadHandover(…, forced: true)` restarts the AI from the pose). A client that
  leaves on purpose calls `repl.ReleaseAuthorities()` (after unsubscribing its zones) and flushes before `Disconnect`, so
  nothing is forced.
- `HandedOver(id, from, to, forced)` on the host; `Handovers`, `ForcedHandovers`, `HandoversInProgress`.

### 2.1 Owned states at scale, and their real timeline

A client that owns many objects (every creature of its zones, not only its avatar) sends them in packet-sized parts on the
unreliable channel: only the changed ones plus each unchanged one every `OwnedRefresh` (0.5 s, loss repair), stalest first
within `OwnedBytesPerSecond` (48 KB/s). The host drops a state older than the one it holds (per object tick). (Before: one
message per tick with every owned object, which could not exceed one packet.) Zone creatures go at `GovernedOwnedRate`
(WYRDMARK: 10 Hz, as the TS owner streams them), and farther than `OwnedRateDistance` from the client's own avatar at
ceil(d / OwnedRateDistance) times less (≤ 4×).

The host relays a client-simulated object's state with **the time its authority captured it** (each snapshot entry of a
relayed object carries its age behind the part's time: 1 bit + 8 bits in 2 ms units; host-simulated entries pay 1 bit). So
every peer interpolates the object on its true timeline — a hand-over between the host and a client no longer compresses or
stretches the track (that showed as a jump), and lag compensation rewinds client-simulated creatures exactly.
`NetTransformState` without a sent velocity extrapolates from samples ≥ 80 ms apart (two close states never throw the
object ahead), and a state that arrives while it was extrapolated is blended in through the visual offset.

**Per-object interpolation delay** (2026-11-27; `repl.AdaptiveInterpolation = true`, off by default so other games keep the
shared delay). Every remote object is drawn `ExtraDelay` further in the past than the
shared `InterpolationDelay` when its states arrive less often (a far object at a few Hz from the rate LOD, a slow owner, a
lossy link): the extra follows the recent largest gap between its states (+ `DelayMargin` 40 ms, ≤ `MaxExtraDelay` 0.6 s,
forgetting over `GapMemory` 3 s) and changes at most `DelaySlew` (25 %) of real time, so the object always has a state on
each side of its render time and interpolates instead of extrapolating and snapping. `ts.PresentedTime` is the time it was
last drawn at (what a lag-compensated claim against it sends). The snap test (`SnapDistance`) allows for turning during the
gap (2 × speed × gap, the speed never taken below `UnknownSpeed`, 6 m/s), so only real teleports snap (beyond ~16 m after a
1 s gap); anything shorter slides in through the visual offset. The client repeats a
spawn acknowledgement on 3 ticks (the host refreshes new objects only once it has one: a single lost ack used to leave a
batch of just-spawned objects stale for the 1 s re-ack, which then snapped).

### 2.2 Entity inputs (`SendInput`)

`repl.SendInput(target, bytes)` from any peer delivers `bytes` to whichever peer simulates `target`
(`repl.InputReceived += (id, from, body) => …`): a hit, a command, a stagger. Reliable and **exactly once across hand-overs**:
the host queues inputs per object and forwards them to the authority; while a hand-over is in progress it holds them and puts
them into the grant; an input that reaches a peer which has just released the object on its own is bounced to the host and
re-routed. On the authority itself the input is delivered at once.

## 3. Interest tied to `WorldStreamer`

- A client's interest is the set of zones it **subscribed**: `zones.Subscribe(zx, zz)` / `Unsubscribe`, or — the intended
  way — `streamer.Add(zones.CreateInterestLayer(radius))`: a stream layer of zone-sized chunks whose Build subscribes and
  whose Release unsubscribes, so interest follows the streamer (its radius, hysteresis, prefetch along the velocity, view
  bias). The zone a player's terrain streams in is the zone whose records and creatures arrive.
- The host uses the subscriptions for: **records** (ops and resyncs only for subscribed zones), **relevancy**
  (`repl.Interest`: an object is relevant to a client only in a zone it subscribed — inside the parallel snapshot build,
  read-only), **ownership** (only subscribed + synced zones). It caps a client at `MaxSubscribedZones` (512) and refuses
  zones beyond 2 × `MaxInterestRadius` (900 m) of its avatar (the client is told).
- A dedicated server streams the world's *simulation* data around every player with its own `WorldStreamer` and one
  `AddFocus` per player (docs/native/streaming.md §1); NetRecords loads zones lazily from the ChunkStore when someone
  subscribes or edits them.

## 4. Record deltas and zone resyncs (`NetRecords`)

Persistent world data — building pieces, containers, drops, removed vegetation, terrain edits — lives in **sections** per
zone. A section changes only by **ops**, deterministic functions the host puts in one order per zone (the zone's revision):

- **Submit** (`records.Submit(zx, zz, "pieces", (ref NetWriter w) => NetKeyedSection.OpInsert(ref w, key, bytes))`): on a
  client the op is applied at once to what it shows (confirmed state + its pending ops) and sent; the host validates
  (`Validate` hook for game rules, then the section's own checks), applies, logs and sends it to every client that
  subscribed the zone (reliable ordered); the submitter learns `Confirmed(seq)` or `Rejected(seq)` (rolled back). An op of
  someone else that the host ordered before mine → what I show is rebuilt (confirmed + my pending ops), `Changed` with
  `Rebuilt`. So every peer's confirmed bytes are equal, and the submitter never waits for a round trip to see its edit.
- **Conflict-safe ops** (`NetKeyedSection`): `Put`, `Delete`, `Insert` (fails if the key exists), `Take` (fails if absent:
  one player gets the drop — WYRDMARK's TS "both can pick it up" limit is gone), `Swap(key, expected CRC, value)`
  (compare-and-set: two players moving items in one chest never duplicate one). `NetBitSection`: `Set`, `Clear`,
  `TestAndSet` (one player gets the berries). `NetTerrainSection`: `SetPoints` (absolute delta + paint per 1 m point —
  what the submitter's own `TerrainData.Edit` produced, so the result never depends on float determinism; concurrent
  strokes on one point: the later in the host's order wins).
- **Canonical bytes = ChunkStore section bytes.** `NetSection.Write` is canonical (sorted keys, trimmed bit sets; the terrain
  section holds each 32 m edit chunk in E2's `TerrainEdits.SaveChunk` format, byte for byte). Saves (`records.SaveTo(store)`
  → `store.Write(zx, zz, name, bytes)`), the host's lazy loads (`store.TryRead`) and zone resyncs are the same bytes;
  `records.ZoneDigest(zx, zz)` hashes them.
- **Resync** when a client subscribes a zone: if its cached revision is still covered by the zone's op log (`LogOps` = 256
  ops / `LogBytesMax` = 64 KB per zone, same host run) it gets only the ops it missed (**delta**), else the zone's section
  bytes (**full**); ops that arrive meanwhile are buffered and applied after it in revision order; a hole in the revisions
  starts a full resync. Clients keep left zones (with their revision) up to `MaxCachedZones` (LRU), so walking back and
  forth over an interest edge costs a few ops. `ZoneSynced(zx, zz)` → the game builds what the records describe.
- **Keys**: `records.NewKey()` — the host's counter persisted in the store's global section `net.records`; clients get
  blocks of `KeyBlock` keys (the next asked for early) — the TS game's 100 000-id blocks.
- **Terrain**: `NetTerrainMirror(records, "terrain.edit", terrainData)` keeps a peer's `TerrainData` equal to the visible
  sections (remote ops write their points through `TerrainData.Modify`, rebuilds rewrite the zone) and shares local strokes:
  `terrainData.Edit(stroke)` (instant) then `mirror.Submit(x, z, radius)` (one op per zone touched).
- Your own sections: subclass `NetSection` (`Apply` atomic + deterministic, `Write`/`Read` canonical, `CopyTo`).

## 5. Encryption and the anti-spoof cookie (`SecureTransport`)

A `NetSession` puts it around a `UdpTransport` by itself (`NetConfig.Encrypt`, on by default; `NetConfig.Security` for the
identity and the pinned fingerprint). Build one by hand only for a transport of your own. What it protects from:
[SECURITY.md](../SECURITY.md#multiplayer).

```
client → ClientHello  0xC1 · ver · "BDVS" · ECDH P-256 public (65) · random (16) · padding → 320 B
server → Cookie       0xC2 · ver · random · time · HMAC-SHA256(secret, address · random · public · time)[16]     42 B, no state
client → ClientHello  0xC3 · … · time · cookie                                                                    320 B
server → ServerHello  0xC4 · ver · random · session id · ECDH public · identity (SPKI, 91) · ECDSA signature (64)   242 B
data   ↔              0xC5 · session id · u64 counter · AES-256-GCM(datagram) · tag (16)          +29 B, AAD = the 13 header bytes
```

- Keys: HKDF-SHA256(ECDH secret, salt = SHA-256 of the transcript) → one AES-256-GCM key per direction; nonce = the 64-bit
  counter (a fresh key per handshake: never reused). Replays: a 1 024-counter sliding window.
- **Server identity**: the transcript is signed with the server's ECDSA P-256 key; `Fingerprint` (hex SHA-256 of its public
  key) is what a client pins (`ExpectedServerFingerprint`; null = trust on first use: `ServerFingerprintOf(host)` tells what it
  proved). A man in the middle needs the server's key. The session's password check (net.md) now runs inside the tunnel.
- **Spoofing**: the server keeps nothing for a ClientHello — it answers with a cookie bound to the source address; only a
  hello that returns a valid fresh cookie (`CookieLifetime` 10 s) creates keys. A spoofed source address costs the server
  one HMAC; every reply is smaller than the request that caused it (no amplification). A live peer's keys are replaced only
  after `ReplaceAfter` (2 s) of silence (a delayed old hello cannot reset a connection).
- Allocation-free per datagram (`AesGcm` per peer and direction, spans); ~2.5 µs per 1 200 B datagram each way on the M4.
- Message transports (Steam) encrypt themselves and do not need it. LAN discovery stays plain.

## 6. Clock sync and lag compensation (`NetHitHistory`)

- **Clock**: the session's ping/pong estimate of the host clock (net.md: lowest-RTT sample of 16, smoothed) is what every
  timestamp uses; the gate measures it under jitter. Remote objects are drawn at `repl.RenderTime` — host time −
  `InterpolationDelay` on a **slewed render clock**: when the session corrects its estimate (it snaps on errors over 250 ms),
  the drawn world runs up to `RenderClockSlew` (20 %) faster or slower until it agrees, instead of every object jumping at
  once (only corrections over `RenderClockSnap`, 1 s, jump).
- **History**: `repl.HitHistory = new NetHitHistory()` on every peer; kinds with `hitShapes` are tracked; poses are recorded
  at the **authority's capture times** (host captures, owned states as they arrive, snapshot states as they are applied),
  so the pose at time t is what a remote player saw when it rendered time t (render time = host time − `InterpolationDelay`).
- **Rewind**: the attacker sends its render time (`repl.RenderTime`) with the attack (an entity input to the target's authority); the authority
  clamps it with `NetHitHistory.RewindTime(claimed, now, rtt, interpolationDelay, maxRewind: 0.5)` and tests
  `Raycast` (hitscan), `OverlapArc(origin, forward, range, halfAngle, hMin, hMax, t)` (melee swings), `OverlapCapsule` /
  `OverlapSphere` (blades, bashes), `Validate(id, point, t, tolerance)` (a client's "I hit it here").
- **Projectiles**: keep the shooter's lag (`now − rewind time` at the shot) with the projectile and step it on the
  authority against `SweepSphere(p0, p1, r, T − lag)`: it hits what the shooter saw moving, without rewinding the world.
- Allocation-free after `Track` (ring per object, pooled), binary search per query, broad-phase by reach.

## 7. Bandwidth budgets and priorities

One budget per client (`BytesPerSecondPerClient`, 64 KB/s), spent in priority order (and fewer bytes to begin with:
`RateDistance` sends objects beyond it from a client's focus every ceil(d / RateDistance) ticks, ≤ `MaxRateDivisor`;
`NetConfig.AckDelay` (0.05 s for WYRDMARK) lets acknowledgements ride on data packets instead of one ack packet per frame —
each datagram costs ~70 B of UDP/IP + packet + encryption headers):
1. control and gameplay — acks, hand-overs, inputs, record ops: always sent, charged to the client (`ChargeBandwidth`);
2. snapshots — what is left, by the priority accumulators (distance, kind, object), unchanged objects cost nothing;
3. zone resyncs — `ResyncBytesPerSecond` (48 KB/s) on top while some wait, nearest zone first, and only while the client's
   link has less than `ResyncBacklog` (96 KB) of unacknowledged reliable data, so a big base never stalls gameplay.
   (`ClientBudget` lets a game lower the snapshot share per client, e.g. while it streams in.)
Client upload: owned states within `OwnedBytesPerSecond`.

## 8. Measured (`tools/check_netzones.cs`, Apple M4, 2026-11-26; machine shared with other agents)

A dedicated-server session (`StartServer`) and 10 clients in one process on simulated time (30 frames / s), real UDP sockets
on 127.0.0.1, every client `SecureTransport` → `NetSim` (35–65 ms each way ± 15 ms, 5 % loss, 2 % duplication, 3 %
reordering); 600 zone-governed creatures (deterministic wander AI whose state is the hand-over blob), 10 players on routes
that cross zones and each other (up to 12 m/s), hits (entity inputs), building / digging / felling / chests / drops;
client 0 walks 600 m away and back; one client leaves gracefully, one crashes, two join.

| | |
|---|---|
| join (10 clients: handshake + session + zone resyncs) | 1.4 s simulated; 10 ECDH + ECDSA handshakes, 384 zone subscriptions, 384 resyncs |
| hand-overs in 130 s | ~1 950 (16 forced by the crash), ~590 zone owner changes |
| two simulators of one creature | **0** frames of 2.37 M creature-frames |
| creatures lost or respawned | **0** (600 net ids unchanged; 600/600 with exactly one simulator at the end) |
| no simulator during a hand-over | p50 133 ms, p95 ~470 ms (the crash: the 6 s timeout) |
| AI state through hand-overs | 584 / 584 creatures within 2 cm (worst 0.6 cm) of the reference path after 130 s and ~1 140 blobs |
| hits through hand-overs | 1 238 / 1 238 applied exactly once, damage 2 504 = 2 504; 285 forwarded by the host, 0 dropped |
| drawn position at hand-overs (clients) | max ~10 m/s apparent (creatures ≤ 3 m/s + smoothing ≤ 6 m/s), 0 single-frame jumps over 0.5 m |
| records (pieces, terrain, veg, chests, drops) | 2 060 (zone, section) pairs byte-equal on every synced peer; ~730 ops; terrain mirrors = E2 chunk bytes (354 chunks) |
| chests / drops | items conserved (12 000), one winner per drop |
| resyncs | ~1 120 full + 153 delta (the walk-away: only the missed ops), 0 revision gaps |
| ChunkStore | 83 zones saved, 210 sections reloaded byte-equal |
| interest | each client's creature set = the server's relevant set = its streamer's 40–43 zones |
| bandwidth per client (10 players, ~120 relevant objects) | in **6.6 KB/s** (7.5 with UDP/IP headers), out **3.3 KB/s** (4.2 on the wire); 34 / 31 datagrams/s |
| TS server, same scenario (`tools/netzones_ts_bench.mjs`, 3 runs) | in 5.2–5.4 KB/s, out 3.0–3.3 KB/s of deflated TCP payload (37.5 KB/s of JSON before permessage-deflate) + TCP/IP headers (~37 segments/s); plain text |
| allocation, quiet window (creatures moving, 36 hand-overs, players standing) | replication 6 B / frame for all 11 peers; ~1 KB / frame in the receive path = the 41 creatures that spawned into interest (new objects) |
| 30-minute soak (30 500 hand-overs, 7 800 ops, 6 leave/join churns; settled heap, every departed peer tracked by weak reference; Debug and Release, with `--stress`) | managed heap 120 → 123 MB after the warm-up; connections, keys, objects, zones, pending ops, resync queues, hand-overs, hit tracks flat |
| clock estimate (2 ms steps) | p95 2.2 ms at 40 ± 20 ms, 3.9 ms at 90 ± 40 ms / 10 % loss |
| lag compensation, RTT ~180 ms + 100 ms interpolation, target 5 m/s | rays 124 / 126 with rewind vs 0 / 126 at the server's now; melee arcs 118 / 118; arrows 127 / 131 vs 0 / 131 |
| security | wrong pin refused; no plaintext on the wire; replays 100 % dropped, tampering and forged cookies dropped; hello 320 B ≥ every reply |
| SecureTransport cost | AES-256-GCM ~2.4 µs per 1 200 B datagram each way; ECDH + ECDSA handshake ~1 ms of CPU |

The comparison with TS: per client, native receives 1.2× the TS server's compressed bytes and sends about the same, for
20 Hz snapshots (TS: 10–15 Hz), encrypted and authenticated datagrams (29 B each), interest by zone instead of everything,
and arbitration/convergence guarantees the TS relay does not have; on the wire (headers included) the two are within
~10 % of each other. Before the bandwidth work (ack coalescing, distance-rate LOD, creature rate) the same run measured in
7.2 / out 6.8 KB/s.

## 9. WYRDMARK: what the port calls

| WYRDMARK (TS `src/net`, `server/server.mjs`) | native |
|---|---|
| `zones{l}` (active zones) → `own{…}` | `streamer.Add(zones.CreateInterestLayer(r))`; `zones.OwnerOf`, `OwnerChanged` |
| `net.authority(x, z)` (raids, spawners, station ticks) | `Svc.Net.Authority(x, z)` → `zones.IsAuthority(x, z)` |
| `net.isAuthority(rec)` / `isPuppet(creature)` | `identity.HasAuthority` (creatures are `zoneGoverned` kinds) |
| creature state stream `ents` 10 Hz + puppets | replication (owned states from the zone owner, snapshots to the others, interpolation) |
| zone owner change (creature changes hands, `setRemote`) | automatic: `TransferAuthority` + `AuthorityChanged(id, gained)` (AI on/off) + `INetHandoverState` (AI target, timers, attack) |
| `chit` / `ack` / `stagger` / `ccmd` / `ckill` forwarded to the owner | `repl.SendInput(creature, bytes)` → `InputReceived` on the authority (exactly once); the ack back = a reply message or the replicated hp |
| `hit` (a creature hits a remote player) | `SendInput(playerIdentity, …)`: the player's own client is its authority (block / parry / dodge decided there) |
| records `new` / `del` / `set` / `mv` | `NetRecords` keyed sections ("recs", "pieces"…: key = `Rec.Id`, value = the record's compact bytes); moving props / ships = replicated objects, not records |
| `terrain` cells | `NetTerrainSection` + `NetTerrainMirror` on E2's `TerrainData` |
| `veg` removed / `pick` | `NetBitSection` (`sub` = veg def index, bit = instance index; `TestAndSet` for picks) — KERNEL.md's "veg.removed" BitSets |
| containers (in records) | `NetKeyedSection` with `OpSwap` (compare-and-set) |
| `key` / `data` (world keys, WORLD.data) | a global section (zone 0, 0 or the game's own reliable messages) |
| `ids` blocks of 100 000 | `records.NewKey()` |
| `locs` / `claim` / `built` (locations built once) | `OpInsert` on a "places.built" keyed section (the first claim wins) |
| welcome snapshot (whole world JSON) | nothing: zones resync as the joiner's streamer reaches them (ChunkStore bytes) |
| `time` / `skip` / clock | `session.HostTime` (+ the game's world-time message) |
| ws JSON, no encryption, password in clear | UDP + `SecureTransport` (or Steam), password hash inside the tunnel |
| Node server | `Wyrdmark.Server` on `DedicatedServer.Run` with these objects; saves = `records.SaveTo(store)` + `store.SaveAsync()` |

**Settings the gate validated for WYRDMARK** (10 players, 64 m zones, a 10 km disc):

```csharp
var cfg = new NetConfig { GameId = "wyrdmark", MaxPlayers = 10, TickRate = 30, AckDelay = 0.05 };
var repl = new NetReplication(session) { TickRate = 20, RateDistance = 64, MaxRateDivisor = 4,          // host
                                         GovernedOwnedRate = 10, OwnedRateDistance = 48,               // clients (creatures)
                                         AdaptiveInterpolation = true,                                 // clients (far objects)
                                         HitHistory = new NetHitHistory() };
// positions over the whole disc: ±8 192 m in 21 bits = the same 7.8 mm steps as the default ±1 024 m / 18 bits
new NetTransformState(8192, 21, NetTransformState.RotationMode.Yaw, velocity: false);   // creatures (TS sends position + yaw)
var zones = new NetZones(repl, 64) { OwnRadius = 96, HandoverMargin = 24, HandoverDelay = 1.5 };
streamer.Add(zones.CreateInterestLayer(radius: 160));   // = TS ACTIVE_R 2 (5 × 5 zones)
```

The kernel's `INet` contract (`Wyrdmark.Sim/Contracts/Services.Net.cs`) maps directly: `Online` = `session.IsConnected`,
`Host` = `session.IsHost`, `Peer` = the local player id, `Authority(x, z)` = `zones.IsAuthority`, `IsAuthority(rec)` =
`zones.IsAuthority(rec.P[0], rec.P[2])` (records) or the identity's `HasAuthority` (live creatures), `Players()` =
`session.People`, `Chat` = a game message.

## 10. Open

- **Cross-zone records**: a record moving between zones is a delete in one and an insert in the other (two ops; a client
  that has only one of the zones sees one of them).
- **Revisions are per host run**: a client cache from before a server restart gets full resyncs (the epoch differs).
  Idle zones (nobody subscribed, untouched for `IdleZoneSeconds`, 60 s) leave the host's memory when they are saved or empty
  (`EvictIdle`, every 5 s); a zone with unsaved data and no store stays.
- **Interest ↔ relevancy**: objects are relevant by zone subscription *and* the kind radius; a game that wants a far
  creature (a flying boss) visible beyond its interest gives the kind `alwaysRelevant` or a larger radius and subscribes
  nothing extra.
- **Owned-state validation** for zone creatures uses the same `ValidateOwned` hook as avatars (a cheating zone owner could
  move creatures; WYRDMARK's trust model is co-op, like TS).
- The handshake is not post-quantum and has no session resumption; a reconnect is a new handshake (~1 ms of CPU per side).
- **Ack coalescing** (`AckDelay`) and the distance-rate LOD are opt-in (defaults keep MALLEUS's behaviour); WYRDMARK sets them.
- The gate runs on simulated time in one process (real UDP sockets): CPU timings per frame are for 11 peers together;
  a real-time two-machine test over the internet (Steam or UDP) is still to do.
