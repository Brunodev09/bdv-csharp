# World streaming, chunk store, jobs v2, budgeted GPU uploads (`[wyrdmark-streaming]`)

Engine package E1 of the WYRDMARK port (2026-11-26). Status: **done for wave 1** — API frozen, gates green (check_streaming, check_jobs), numbers vs
Chrome in §7. The terrain, gpuinst, ocean and physics agents code against the signatures below.

| Piece | Assembly / file | What |
|---|---|---|
| `WorldStreamer`, `StreamLayer<T>`, `NodeStreamLayer` | BdvEngine.Core `World/Streaming/*.cs` | chunked world service: layers per chunk size, worker `Prepare`, budgeted main-thread `Build`, priority + prefetch, cancellation, LOD swaps, stats |
| `Jobs` v2 (`JobHandle`, `Jobs.Run`, `Jobs.ScheduleFor`, `Jobs.Combine`, sync points) | BdvEngine.Core `Core/Jobs*.cs` | task graph on persistent workers: handles, dependencies, priorities, async completion on the main thread, cancellation, 0 B steady state. `Jobs.For` is unchanged |
| `ChunkStore` | BdvEngine.Core `World/Streaming/ChunkStore*.cs` | versioned binary per-chunk deltas over a regenerated world, region files, atomic multi-file commits on a background thread, migrations, CRC |
| `GpuUploads`, `GpuFence`, `Mesh.Upload()` | BdvEngine `Graphics/GpuUploads.cs` (+ `GpuFence` in Core) | meshes / textures / layers / custom GPU writes prepared off-thread, uploaded on the main thread within a per-frame ms + byte budget, fences the streamer waits on |
| `GlbLoader.Decode` / `Instantiate`, `StreamedAssets` | BdvEngine `Core/GlbLoader.Stream.cs`, `Assets/StreamedAssets.cs` | the exported WYRDMARK assets (`wyrdmark/port-assets/` GLBs) decoded on workers, instantiated on the main thread with fenced uploads, shared, refcounted, evicted after a linger |

Gates: `dotnet run -c Release tools/check_streaming.cs` (+ `--webgpu`), `dotnet run -c Release tools/check_jobs.cs`.
Sketch: `sketches/stream_flight.cs` (a synthetic 10 km disc flown at sprint speed).

## 1. WorldStreamer

```csharp
var streamer = new WorldStreamer("world") { BudgetMs = 2.0 };      // main-thread Build + Release time per frame, all layers
streamer.Add(new StreamLayer<TileData>
{
    Id = "terrain.tiles", ChunkSize = 64, Radius = 1200,             // load radius (m); unload at Radius × (1 + Hysteresis) + ChunkSize / 2
    Lods = [256, 640],                                               // optional: LOD 0 within 256 m, 1 within 640 m, 2 beyond
    Exists = (x, z) => x * x + z * z < 80 * 80,                      // optional: chunks outside the world never stream
    Create = () => new TileData(),                                   // payloads are POOLED: reused after Release (no GC while streaming)
    Prepare = static (c, d, ct) => { … },                            // WORKER thread, pure CPU (generation, meshing, collider data)
    Build = static (c, d, b) => { …; b.Await(GpuUploads.Mesh(d.Mesh)); return true; },   // MAIN thread; false = continue next frame
    Ready = static (c, d) => …,                                      // optional, MAIN: every fence of the build is done (show it now)
    Release = static (c, d) => …,                                    // MAIN: the chunk left (or was replaced)
    Reset = static d => d.Clear(),                                   // optional: before the payload goes back to the pool
    Update = static (c, d, distance, dt) => …,                       // optional, MAIN, every frame for shown chunks
});
streamer.SetFocus(camera.Position, camera.Forward, playerVelocity);   // every frame (several foci: AddFocus, for a server)
streamer.Update();                                                    // every frame on the main thread (or streamer.AttachToEngine())
```

- **Chunks** are square, world-aligned, `StreamChunk { X, Z, Size, Lod, Version }` (`Min`, `Max`, `Center`, `Key`).
  A layer is one chunk size; several resolutions = several layers (e.g. 32 m detail tiles to 512 m, 256 m far tiles to
  5 km) or one layer with `Lods`.
- **Prepare** runs on the job system's graph workers (`JobPriority` per layer, default `Low` = streaming QoS), many chunks
  at once (`MaxInFlight`). It must only read data nobody writes meanwhile (world generator, `ChunkStore` reads are
  thread-safe) and write its own payload. `ct.IsCancelled` turns true when the chunk is no longer wanted (or replaced):
  long prepares poll it and return early; the result is then discarded and the payload goes back to the pool.
- **Build** runs on the main thread inside `BudgetMs`: nearest/most important first; the next build starts only if its
  predicted cost (the layer's recent builds: mean + 2 × mean deviation, the RTT-estimator rule, so a layer with varying
  builds is planned for its slow ones) still fits this frame (one build per frame always runs, so streaming never
  stalls). Return `false` to be called again next frame (a big chunk built in slices). `b.Await(fence)` (from
  `GpuUploads`) delays `Ready` until the GPU data is uploaded, so a chunk appears whole, never half-built.
- **Priority** (lower first) = distance from the focus to the chunk's nearest point, with the focus also projected
  `Prefetch` seconds ahead along its velocity (chunks ahead load before they are inside `Radius`; capped at half the radius),
  scaled up to `× (1 + ViewWeight)` for chunks behind the view direction (not within one chunk of the focus), plus
  `PriorityBias` metres; `Order` breaks ties (MALLEUS `Priority`).
- **Hysteresis**: a chunk loads inside `Radius` (or the prefetch window) and unloads beyond `Radius × (1 + Hysteresis) +
  ChunkSize / 2` from both the focus and the prefetch point; LOD changes need the distance to cross the threshold by
  `LodHysteresis` (fraction).
- **Rebuilds without holes**: `streamer.Invalidate(layerId, x0, z0, x1, z1)` (terrain edits) and LOD changes prepare a
  replacement payload while the old chunk stays visible; the swap (`Ready` new, then `Release` old) happens in one frame.
- **Cancellation**: stale queued work is dropped, stale running prepares are cancelled (`Jobs.Cancel` + `ct`), prepared but
  stale payloads are recycled without a Build. Every Build is matched by exactly one Release.
- **Lookups**: `layer.TryGet(cx, cz, out T data)` / `layer.TryGetAt(x, z, out …)` return a resident chunk's payload (main
  thread), e.g. collider heights for physics.
- **Scans** (the wanted set + priorities) run per layer when a focus moved `ChunkSize / 8` (at least `RescanDistance`,
  4 m) or `RescanSeconds` (0.25 s) passed: the 512 m far layer does not rescan every 4 m of a gallop. `Rescan()` forces one
  (teleports). Stats: `ScanMs`, `ScanMsMax`, `layer.Scans`.
- `streamer.Ready(radius)` — every layer's chunks within the radius (capped by each radius) are built (the loader waits on
  it with a big `BudgetMs`); `Pending`, `Clear()`, `Layers`, `WorldStreamer.All` (the editor's list).
- **Stats** (plain public fields, the editor reads them): per layer `Wanted, Resident, Queued, Preparing, Prepared,
  Building, Uploading`, totals `Prepares, Builds, Releases, Cancelled, Discarded, Swaps`, `PrepareMsAvg/Max`,
  `BuildMsAvg/Max`, `Slices`, `Faults`; `layer.LiveChunks`, `PeakLiveChunks`, `PayloadsCreated`, `Scans`; per streamer
  `FrameMs`, `FrameMsMax`, `ScanMs`, `OverBudgetFrames`, `InFlight`, `Scans`, `Describe()`. The editor's Stats panel lists
  every streamer and layer (plus GpuUploads and the job graph).
- **Allocation**: the steady state allocates nothing in the streamer (pooled chunk states and payloads, no LINQ, struct
  sorts with a cached comparison, cached delegates). What a layer's own Prepare/Build allocate is the layer's business (pool your arrays).

### NodeStreamLayer (scene nodes, MALLEUS's `StreamLayer` contract)

```csharp
streamer.Add(new NodeStreamLayer("trees.near", chunk: 64, radius: 260)
{
    PrepareObj = (c, ct) => PlanCell(c),                         // worker → any object
    BuildNode = (c, plan, b) => MakeNode(plan),                  // main → SimObject (WORLD coordinates) or null
    DisposeNode = node => …, UpdateNode = (node, dist, dt) => …,
});
scene.AddObject(streamer.Root);    // built nodes go under it; hidden until their fences are done
```

MALLEUS (`Malleus/World/Streamer.cs`) maps onto it 1:1: `Cell` → `chunk`, `Radius`, `Priority` → `Order`, `Prepare(cx, cz,
size)` → `PrepareObj`, `Build(cx, cz, size, prep)` → `BuildNode`, `Dispose`, `Update`, `Streamer.Rebuild` → `Invalidate`,
`Ready(r)`, `BudgetMs`, `Focus` → `SetFocus`.

## 2. Jobs v2 (task graph)

`Jobs.For` (the allocation-free parallel-for of the frame's hot loops, AboveNormal workers) is unchanged. Next to it, a
task graph on its own persistent workers:

```csharp
JobHandle a = Jobs.Run(static s => Generate((Tile)s!), tile, priority: JobPriority.Low);        // async job (cached delegate + state: 0 B)
JobHandle b = Jobs.ScheduleFor(n, 64, _meshRows, after: a);                                      // parallel-for as a graph node
JobHandle c = Jobs.Run(new BakeJob { … }, after: Jobs.Combine(a, b));                              // struct IJob (pooled per type: 0 B)
c.ThenOnMain(static s => Upload((Tile)s!), tile);                                                  // completion callback on the main thread
Jobs.Run(static s => …, st, sync: JobSync.FrameEnd);                                               // must finish before this frame renders
c.IsCompleted; c.Complete();  Jobs.Cancel(c);  Jobs.IsCancellationRequested  (inside a body)
```

- **Priorities** `High` (frame work: AI think, culling lists), `Normal`, `Low` (streaming, bakes, saves) — strict order
  between queues; workers raise/lower their macOS QoS class per priority (Low = `Utility`), so background work never
  competes with the main thread, the submit thread or `Jobs.For`'s workers.
- **Dependencies**: `after:` one handle or `Jobs.Combine(…)` (any number); a job is queued when all are done. A cancelled
  or faulted dependency still releases its dependents (they can check `Jobs.StatusOf(h)`).
- **Waiting** (`Complete`) helps: the waiting thread runs queued jobs of equal or higher priority (the awaited one first
  when it is runnable), then parks. Never waits on a Low job's queue from the main thread unless the awaited job is Low.
- **Sync points**: `JobSync.FrameEnd` (waited at `EngineFrame.End`, before rendering), `JobSync.NextFrame` (waited at the
  next `EngineFrame.Begin`, so the job overlaps the render); `Jobs.Sync(sync)` for servers and tools. `Jobs.PumpMain()`
  runs main-thread completions (called at `EngineFrame.Begin` automatically).
- **Exceptions** in a graph job are caught, counted (`Jobs.Faults`), logged (first 8) and `Complete()` rethrows them as an
  `AggregateException` while the record is still known; dependents still run.
- **Steady state allocates 0 B** (pooled records, ring queues, per-type struct pools). Handles are generational: a handle
  whose record was recycled reads as completed.

## 3. ChunkStore (saves for a regenerated world)

```csharp
var store = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 3, Seed = seed, ChunkSize = 64, RegionChunks = 32 },
                           schemaUpgrade: (st, from, to) => …);                 // optional whole-store migration
store.Section("recs", 2).Migrate(1, (ref ChunkReader r, ChunkWriter w) => …);  // per-section versions + steps (1 → 2, chained)
store.Write(cx, cz, "recs", w => { w.VarInt(n); … });                          // main thread: replaces the chunk's section
if (store.TryRead(cx, cz, "recs", out ChunkReader r)) { … }                    // any thread (Prepare): a span over the bytes
store.Global.Write("world", w => …);  store.Global.TryRead("world", out r);    // world-level data (keys, time, ids)
store.Remove(cx, cz, "veg.removed");                                            // back to the regenerated state
SaveTicket t = store.SaveAsync();  t.IsDone; t.Wait(); store.Flush();         // background, atomic
```

- Absent chunk = pristine (regenerated from the seed). A section is bytes + its version; helpers: `ChunkWriter` /
  `ChunkReader` (varints, floats, halfs, strings, spans), `BitSet` (removed instances: `Set/Get/Count`, run-length
  encoded on disk), `QuantizedFloats(span, step)` for terrain edit tiles (zigzag deltas, zero runs collapsed: a sparse 65²
  edit tile costs a few hundred bytes, exact to ± step / 2), `Crc32`.
- Disk: `manifest.bin` (the commit point: header, schema, seed, global sections, the region list with generations) + one
  file per region (32 × 32 chunks): a chunk table + per-chunk blobs (Brotli when it pays, CRC-32 each). `SaveAsync`
  snapshots the dirty regions (references to immutable section arrays: microseconds on the main thread), writes new region
  files under new generation names on a background thread, fsyncs, then atomically replaces the manifest; old
  generations are deleted after the commit. A crash at any point leaves the previous save loadable; a corrupt chunk is
  skipped and reported (`store.Corrupt`), the rest loads.
- Reads are lazy (a region's table on first access, a chunk's blob on first read) and thread-safe; sections are
  copy-on-write (a reader or a save snapshot keeps the bytes it got). Migration steps run on read and the upgraded bytes are
  written back by the next save. `Chunks()` lists every stored chunk, `Corrupt`, `Migrated`, `LastSave`, `DirtyRegions`.

## 4. GpuUploads (budgeted uploads of streamed data)

```csharp
var mesh = new Mesh(verts, idx);               // CPU-only constructor: safe on a worker (no GPU call until uploaded)
GpuFence f = GpuUploads.Mesh(mesh);            // main thread: queued; uploaded before a frame renders, within the budget
GpuUploads.Texture(name, w, h, rgba, opts, onDone);  GpuUploads.TextureInto(tex, w, h, rgba, opts);
GpuUploads.TextureLayer(array, layer, x, y, w, h, rgbaBytes | floats);   GpuUploads.MeshVertices(pooledMesh);
GpuUploads.Custom(static s => …, state, bytes);       // any GPU write (storage buffers, instance pools) in the same budget
b.Await(f);                                    // inside a StreamLayer Build: Ready runs once it is uploaded
GpuUploads.Cancel(f); GpuUploads.Drain();      // drop a queued upload; upload everything now (loaders)
GpuUploads.BudgetMs = 1.5; GpuUploads.BudgetBytes = 24 << 20;   // stats: Queued, QueuedBytes, LastMs, LastItems, MaxMs, TotalBytes, OverBudgetFrames
```

- The engine pumps the queue once per frame after the game's tick (`Engine` → `GpuUploads.Pump()`), on the main thread,
  in priority / FIFO order until the ms or byte budget is reached (the first item always goes, so nothing starves).
- `Mesh.Upload()` makes a mesh's GPU buffers now (vertices, indices, custom attributes); `Mesh.IsUploaded`.
- The budget is planned, not just checked: each kind's upload cost is learned (ms per KB, mean + 2 deviations; the run's
  very first upload pays one-time setup and is not a sample), and the next item starts only if it is predicted to fit.
- **Allocation-free per-chunk meshes**: keep fixed-size tiles in a pool of (mesh, vertex array, node); a worker refills the
  array in place in `Prepare`, `Build` queues `GpuUploads.MeshVertices(mesh)` (→ `Mesh.VerticesChanged()`: bounds + one
  `BufferSubData` into the existing buffer) and re-parents the pooled node; `Release` puts the triple back. No new arrays,
  no new GPU buffers, no garbage — the rig sketch's terrain tiles stream this way. Float texture-array layers (height /
  mask tiles): `GpuUploads.TextureLayer(array, layer, x, y, w, h, float[])`.
- A queued mesh that gets drawn before its turn uploads at that draw as before (lazy upload) — streamed content is hidden
  until its fence is done (`NodeStreamLayer` does this), so it never is.

## 5. Streaming exported assets (GLB from `wyrdmark/port-assets/`)

Every WYRDMARK model is exported from the TS game (PORT_BRIEF.md "ASSETS ARE EXPORTED"); the streamer loads those files,
it never makes geometry of its own (the `stream_flight` sketch's island, trees and rocks are an **engine test rig —
placeholder geometry**, screenshots `rig_*`).

```csharp
// any thread (a Prepare, the loader): read + decode once — file IO, JSON, accessors, interleaving, PNG/JPEG decode
GlbDecoded d = GlbLoader.Decode(path);
// main thread (a Build): the node tree; meshes and texels go through GpuUploads, fences of what is not on the GPU yet
var fences = new List<GpuFence>();
SimObject model = GlbLoader.Instantiate(d, world.NextId, fences);
foreach (var f in fences) build.Await(f);          // the chunk shows when its models are uploaded

// the cache: one decode / upload per file, shared by every chunk that uses it (shared meshes → instancing)
StreamedAsset fir = StreamedAssets.Request(manifest["fir_lod0"]);   // any thread; decode queued once (Low priority)
// Prepare (worker): fir.Job.Complete();   Build (main): fir.AddRef(); var n = fir.Instantiate(world.NextId, fences);
// Release (main): fir.Release();   — nobody holding it for StreamedAssets.LingerSeconds (20 s) → evicted (meshes disposed)
```

- `Instantiate` builds the same tree, components, materials, skins and clips as `GlbLoader.Parse` (one code path:
  `ParseCore`); repeated instances of one decoded file share its `Mesh` objects (one GPU buffer, auto-instancing applies),
  its materials (registered once by name) and its textures (made blank at once so materials can bind them; their texels
  upload through `GpuUploads.TextureInto`).
- Instanced vegetation does not need node trees at all: take `d.AllMeshes` (or the per-LOD GLBs) as the shared meshes of
  the instanced pools and stream only per-chunk instance data (the gpuinst package's chunk-addressable buffers).
- The port-assets manifest maps ids → files (+ content hashes); `StreamedAssets` keys by path, so a manifest reader is a
  dictionary in front of `Request`.
- Formats: GLB with embedded PNG / JPEG (StbImageSharp). **KTX2 / Basis is not supported** (no transcoder in the engine
  and no downloads allowed): port-assets should embed PNG, or write texture-array layers as raw RGBA8 (`GpuUploads.TextureLayer`).

## 6. Design notes (why it is built this way)

- **Where the browser build pays**: WYRDMARK in Chrome generates terrain heights on 2–4 web workers but builds every
  terrain mesh, fills every vegetation zone and activates zones on the main thread, unbudgeted; a zone arrival costs what it
  costs (veg.fill 14–35 ms per arrival before the QA fix). Here every CPU step of a chunk — generation, meshing, scatter,
  collider data, GLB decode — runs on the graph workers at the streaming QoS; the main thread only creates engine objects
  (`Build`) inside a measured budget, and uploads go through their own budget.
- **One build per frame always runs** (progress guarantee), further builds only when the layer's moving cost estimate still
  fits the frame's remaining budget. Expensive builds can slice themselves (`Build` returns false, `b.TimeLeftMs`).
- **Chunks appear whole**: Ready waits for the build's GPU fences; replacements (LOD, invalidation) are swapped in one frame
  (Ready new, Release old), so there is never a hole and never a double.
- **Determinism**: a chunk's payload depends only on (layer, X, Z, LOD, version) and the world data; build order follows
  priority and timing, results do not (check_streaming S1: same digest for any budget, any in-flight limit, 1 or 9 workers).
- **Pooling**: chunk slots and payloads are pooled per layer (payloads made ≤ the peak of live chunks), the scan uses no
  LINQ and struct-free sorts over reused lists, jobs are pooled records: 0 B per streaming frame once warm (S4). What a
  layer allocates inside its Prepare (new vertex arrays per chunk) is the layer's — prefer fixed-size tiles in pooled
  payloads, GPU tiles in texture arrays (`GpuUploads.TextureLayer` float/RGBA overloads) and shared meshes.
- **Saves**: deltas only (an untouched chunk costs 0 bytes), region files so a 10 km world is ≤ 25 files, a commit is one
  atomic rename of the manifest; dirty chunks are tracked per region so a snapshot visits only them.

## 7. Measured (M4 10 cores, shared with 5–20 other agents' builds and games; load 15–60, swap in use — ranges)

**Main-thread streaming cost per frame while the player sprints (7.2 m/s, WYRDMARK's run speed).**

| | p50 | p95 | p99 | max | frames > 2 ms |
|---|---|---|---|---|---|
| WYRDMARK in Chrome, Hearthmeads (terrain.update + worker replies incl. mesh builds + veg.fill), 25 s, ~26 fps | 0.4 ms | 5.1 ms | 13.4 ms | 107 ms | 61 / 650 |
| WYRDMARK in Chrome, Gloamwood (stamina refilled), 25 s, ~25 fps | 0.2 ms | 3.6 ms | 8.4 ms | 17 ms | 62 / 632 |
| native rig, WebGPU, 7.2 m/s (streamer + GpuUploads), 29 s at 60 fps | 0.002 ms | 0.29 ms | 0.36 ms | 5.7 ms | 5 / 1739 |
| native rig, 40 m/s (sailing / riding) | 0.010 ms | 0.31 ms | 0.66 ms | 7.5 ms | 5 / 1739 |
| native rig, 120 m/s (debug flight, 8 000 terrain tiles built in 29 s) | 0.11 ms | 0.49 ms | 1.31 ms | 9.9 ms | 12 / 1739 |

Chrome: `src/qa/tools/perf.mjs "/?quick=1&biome=…&tod=12"` with `tools/baselines/wyrdmark/sprint_stream.js` (scripted sprint,
per-rAF sums of the wrapped functions), headless Chrome 1600×900, the dev server already running. Native:
`dotnet run -c Release sketches/stream_flight.cs -- --fixed-dt 0.016667 --exit-after 1800 --speed 7.2`, hidden window at
the display rate (the frame interval stayed at 16.67 ms p99 for 7.2 / 40 / 120 m/s). The content differs (the rig streams
five placeholder layers: ~2 000 terrain tiles to 1.5 km in three LODs + ~300 far tiles to 5.6 km + trees, rocks and
collider heightfields — more chunks than WYRDMARK's quadtree shows); what is compared is the cost of streaming on the
frame's thread. The rig's remaining max spikes are scans that create many slots at once and GC of the rig's own per-chunk
scatter arrays (gen2: 1 per run); the streamer core allocates 0 B per frame (check_streaming S4).

Before the per-layer rescans, the predictive budgets and the pooled tile meshes the same rig measured p99 2.1 / 3.1 /
6.5 ms and max 18 / 25 / 42 ms at 7.2 / 40 / 120 m/s (scans of every layer every 4 m, ~60–220 MB of per-chunk vertex arrays
per run → gen2 collections).

Other numbers: start area (930 chunks) ready in 130–560 ms with the loader budget (40 ms/frame); a terrain tile prepare
0.1–0.6 ms on a graph worker; a build 1–4 µs; graph job overhead ~2 µs per dependent hop (check_jobs G10); `SaveAsync`
of 2 392 dirty chunks: 1.5–7.6 ms snapshot on the main thread (200+ ms under heavy swap), 160–330 ms written in the
background, 536 KB on disk; a GLB decoded on a worker in 26–28 ms, instantiated in 7–12 ms with its uploads fenced
(synchronous `Parse`: 7–8 ms on the main thread, every byte of it).
