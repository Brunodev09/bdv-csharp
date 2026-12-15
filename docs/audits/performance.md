# Performance: C# ports vs three.js originals (audit, 2026-10-05; update 2026-10-06)

## Update 2026-10-06: compiled three.js games (`tsnet`) and the three renderer's draw path

**Question.** Netherreign compiled to C# (`tools/tsnet`) ran no faster than the same game in Chrome: 6.9 ms against 6.8 ms. It also issued more draw calls: 1 769 against Chrome's 1 463. Why so many draw calls, and why no faster?

**Short answer.**
- **Where the extra draws came from: one `BatchedMesh`, not material clones.**
  - The scene census is the same on both sides: 106 meshes, 679 `InstancedMesh` with 2 137 instances, 29 skinned meshes, and one `BatchedMesh` (the nature layer, 152 geometries in use).
  - three draws that `BatchedMesh` as **one** multi-draw per pass. The engine drew one instanced draw per geometry, in both the shadow pass and the main pass. That is ~300 extra draws.
  - Everything else was already one for one with three: 1 448 calls in the scene pass (727 shadow + 737 main), plus ~15 post passes.
- **The fix: automatic batching** (`renderer.autoBatch`, on by default).
  - Netherreign now issues **~230 draw calls** per frame; Chrome issues 1 463.
  - The pixels are identical with batching on and off (`tools/check_autobatch.cs`).
  - Each remaining draw is also cheaper: fewer program binds, cached uniform values, ranged uploads, no per-frame garbage in the sync.
- **Result, Netherreign** (deterministic `--vt` run, interleaved pairs at load 3–7):
  - The compiled game runs **0.75× Chrome's frame time**: 5.23 ms vs 7.0 ms, and 8.64 vs 11.5.
  - Against the engine before this work it runs 0.61–0.68×: 8.6 → 5.2 ms.
  - With the load at 7–11, both sides slow down and swing ±40%. Paired runs then put it at 0.84–1.30× Chrome; see *Caveats*.
  - The ≤ 4 ms goal is not reached.
- **Where the rest of the frame goes** (quiet run, 5.2 ms):
  - three's per-frame scene sync: 1.6 ms.
  - Draw lists and GL submission: 2.1 ms. About 1.0 ms of that is inside GL draw calls, including one synchronous ~0.2–0.5 ms command-buffer submit by Apple's driver.
  - Game code: ~0.8 ms.
  - DOM and present: 0.4 ms.
  - All of it runs on one thread, while Chrome runs GL in its GPU process. The remaining lever is threading, which belongs to the WebGPU backend work.
- **Darker Below title menu:** 18–23 ms before, **4.4–5.8 ms** now, against Chrome's 7.3–7.7 ms in the same rounds (0.60–0.75×). The cost was the DOM compositor: every filtered layer was blurred at full resolution, every frame.
- **Darker Below raid:** 6.5 ms now, against Chrome's 8.4 ms in the same round (0.77×). Before this work it was 11.7–12.9 ms, measured in the heavy-load rounds.
- **Nova Roma:** 3.6–5.5 ms before, **2.4–2.6 ms** now, against Chrome's 3.4–4.2 ms (0.61–0.71×). Its DOM pass now takes 0.5–0.66 ms of GPU, down from ~1 ms.

### Method
- **Machine and build.** Release builds on an Apple M4 MacBook Air (fanless), 1600×900.
  - The machine was shared with other agents' sessions all day, at load average 3–20.
  - The load average is recorded with every run.
- **Harness.**
  - Engine side: `tsnet run <game> --bench 600 --size 1600x900` (docs/TSNET.md §10.9).
  - Chrome side: headless Chrome 154 with ANGLE Metal and uncapped rAF, through `tools/tsnet/web/chrome_bench.mjs` (Netherreign) or `chrome_bench_page.mjs <url>` (any page).
- **Deterministic Netherreign.**
  - Both sides use the same virtual clock and the same warm-up frame count: `--vt "seed=1;uuidSeed=0x5eed;start=playing;pause=0;frames=1000000" --bench-warm-frames 300`, and `chrome_bench.mjs --vt --warmframes 300` on Chrome.
  - So both measure the same stretch of the game.
- **Other games.** Real-time, 5 s warm-up. Hand ports use `--bench-warm 9000`.
- **[malleus-environment] GPU and memory in `[bench]`.** On WebGPU the report adds `gpu` (median / p95 / mean of the frame's GPU time, render-pass timestamps from the first pass to the last — idle gaps between passes included), plus `workingSetMB` (resident set) and `managedMB` (GC heap). macOS has no peak working set and Metal allocations are not all resident pages: sample `footprint <pid>` for the phys_footprint (GPU memory included) — the same tool on Chrome's process tree.
- **"Before".** The same commands on a pristine copy of the engine taken at the start of the work. Only `--bench-warm-frames` and the GC-frame split are ported into its bench code.
- **Sampling.**
  - 4 interleaved rounds: new, Chrome, before, next game, and so on, about 30 s apart.
  - Tables give the median over rounds of each run's median frame, plus the range.
- **Draw counts.**
  - Engine: `BDV_DRAWSTATS=1`, broken down per pass, lane and program, with CPU time inside the draw calls.
  - Chrome: `tools/tsnet/web/chrome_draws.mjs`, which wraps `renderBufferDirect` and each `render()` call.
  - A multi-draw counts as one call on both sides.

### Draw calls per frame, Netherreign

| Pass | Chrome (three r186) | Engine before | Engine now |
|---|---|---|---|
| Shadow map | 727 (672 InstancedMesh, 24 meshes, 30 skinned, 1 BatchedMesh multi-draw) | ~878 (BatchedMesh: 152) | 100 (47 batches, 30 skinned, 15 InstancedMesh, 8 single) |
| Main (opaque + transparent) | 737 | ~888 (BatchedMesh: 152) | 108 (44 batches, 35 skinned, 15 InstancedMesh, 10 single, 4 transparent) |
| Post (bloom chain, battlemap composite, output) | ~16 | ~16 | ~16 |
| Window (engine copy + DOM) | — (compositor) | ~9 | ~8 |
| **Total** | **1 463** | **1 769** | **~232** |

More numbers for the frame now:
- The batches issue 673 index ranges inside their multi-draws (`subDraws`) and 54 single-range draws.
- Program binds: 80, plus 26 skipped because the program was already bound.
- Uniform calls: 425, VAO binds: 224, texture binds: 149.
- Buffer uploads: 3.8 per frame, 41 KB.

### What each change contributed (Netherreign `--vt`, load 3–6 unless noted)

| Change | Effect |
|---|---|
| Automatic batching (`AutoBatchPlanner` + GL submission in `MeshRenderer.Batching.cs`) | Draws 1 769 → 232. Round 1 of the matrix: 8.49 ms with `BDV_AUTOBATCH=0` vs 5.87 ms on. Earlier A/B pairs: 11.1–19.5 → 13.1 ms at load 6–10. Under heavy load the difference disappears into the noise (rounds 2–4: 0.92–1.24×). |
| Dynamic-call path in the tsnet runtime (`JsDyn`: compiled coercers and invokers instead of reflection + `DynamicInvoke`), closure-free sync | Allocations 3.4–5.3 MB → 0.62–0.66 MB per frame, and gen-0 GCs per 600 frames 210–335 → 44. This is most of the before→now gap in the `--vt` stretch, where base takes 9.6–15.9 ms. |
| Per-draw state: program-bind skipping, per-program uniform value cache, item data uploaded only when changed | 425 uniform calls and 80 program binds per frame. Apple's GL defers this state to the next draw, so these reduce GL call count more than frame time. |
| `updateRanges` and index updates honoured by the geometry bridge | Partial attribute updates upload only the changed span. Index updates used to be ignored entirely: a parity bug, now fixed. |
| BatchedMesh instance sync (per-component versions, components detached instead of unloaded) | Fixes stale instances on screen: GL buffer names were reused under a cached VAO. Same pixels on and off. |
| ImGui draw skipped when ImGui has nothing to draw | About 25 GL state backups/restores per frame fewer. |
| Window copy skipped when the page's opaque background covers the window | ~0.12–0.16 ms GPU on the Darker Below menu. |
| DOM compositor (reduced-resolution blur; cached filtered layers; transform-animated layers rastered once and resampled; expensive static runs rastered once; clip-rect quad clamping; alpha-0 culling) | Darker Below menu DOM pass ~10 ms GPU → 0.8–1.0 ms. Nova Roma DOM pass ~1 ms → 0.5–0.66 ms (a full-screen opacity-0 overlay was being drawn). |

### Results: final code, moderate load (2 interleaved rounds after all gates passed, load 3–7; ms per frame, round 1 / round 2)

| Scene | Compiled now | Compiled before | Chrome | Now / Chrome | Draws now / before / Chrome |
|---|---|---|---|---|---|
| Netherreign `--vt` | **5.23 / 8.64** | 8.63 / 12.67 | 7.0 / 11.5 | **0.75 / 0.75** | 231 / 1 771 / 1 464 |
| Netherreign `--vt`, `BDV_AUTOBATCH=0` | 11.39 / 11.92 | | | | 1 770 |
| Darker Below title menu | **5.80 / 4.40** | (18–23, below) | 7.7 / 7.3 | **0.75 / 0.60** | 244 / 312 / — |
| Darker Below raid (crypts) | **6.51** | (11.7–12.9, below) | 8.4 | **0.77** | 335 / ~430 / — |
| Nova Roma quick start | **2.56 / 2.42** | (3.6–5.5, below) | 4.2 / 3.4 | **0.61 / 0.71** | 55–67 / 160 / — |

Other measures, Netherreign `--vt`:
- **p95:** 12.2 / 16.0 ms now, against Chrome 8.7 / 20.8 and 17.7 / 23.5 before.
- **Main-thread CPU per frame:** 5.5 / 9.6 ms now, against 8.5 / 12.6 before.
- **Allocation:** 0.61 MB per frame now, with 44 gen-0 GCs per 600 frames. Before: 2.9–3.5 MB and 180–223 GCs.

### Results under heavy load (4 interleaved rounds earlier, load 5–11; median [range])

| Scene | Compiled now | Compiled before | Chrome | Draws now / before / Chrome |
|---|---|---|---|---|
| Netherreign `--vt` | 13.2 [5.9–15.1] | 13.8 [9.6–15.9] | 11.5 [7.0–11.7] | 231 / 1 771 / 1 464 |
| Darker Below title menu | 5.37 [4.9–5.8] | 20.3 [18.2–22.8] | 6.9 [4.9–7.6] | 244 / 312 / — |
| Darker Below raid (crypts) | 10.9 [8.7–12.2] | 12.4 [11.7–12.9] | 9.9 [9.8–12.2] | 323 / 438 / — |
| Nova Roma quick start | 2.56 [2.53–2.61] | 4.11 [3.56–5.49] | 2.65 [2.4–3.8] | 61 / 160 / — |

Per-round ratios of compiled now to Chrome:
- Netherreign: 0.84, 1.29, 1.01, 1.30.
- Darker Below menu: 1.15, 0.65, 0.84.
- Darker Below raid: 1.24, 1.04, 0.95.
- Nova Roma: 1.06, 0.98, 0.69, 0.94.

Ratios of compiled now to compiled before:
- Netherreign: 0.61, 1.21, 0.74, 0.97.
- Darker Below menu: 0.24–0.28.
- Darker Below raid: 0.67–1.04.
- Nova Roma: 0.46–0.72.

At this load, single-threaded work suffers most. Chrome's GL runs in its GPU process, so it degrades less.

Hand ports (`src/Examples`): these use the engine's own renderer, which batching does not change (`WorldEnvironment.AutoBatch` stays off). The table is a check that they did not get slower.

| Hand port | Now | Before | Ratios per round |
|---|---|---|---|
| Netherreign | 7.35 [6.0–7.6]; final rounds 6.09 / 6.02 | 8.66 [5.3–10.0]; final rounds 6.31 / 6.06 | 1.12, 1.04, 0.75, 0.72; final 0.97, 0.99 |
| Darker Below raid | 10.5 [6.2–10.7] | 8.95 [6.6–10.0] | 1.24, 0.95, 1.03, 1.15 (GPU-bound: fence waits up to 2.8 ms on both) |
| Nova Roma | 2.37 [2.07–2.42] | 2.48 [2.34–2.63] | 0.84, 1.01, 0.97, 0.91 |

Other measures, now vs before:
- **Main-thread CPU per frame** tracks frame time. On the quiet Netherreign run the main thread spends 5.5 ms CPU in a 5.2 ms frame.
- **Netherreign p95:**
  - Driven by gen-0 GCs (7.5 vs 5.1 ms frames) and game-logic bursts.
  - The game in its later states is heavier on both sides: at frame 1 500 of the `--vt` run, 18.6 ms compiled vs 18.5 ms Chrome, with js 16 ms.
- **Darker Below raid allocations:** 8.3 MB → 4.4 MB per frame. These are the game's own runtime geometry generation (AO bakes, closures, boxed numbers). That is tsnet-compiled code, and its GCs set the raid's p95.

### Render thread
Not done; superseded by the WebGPU backend.

An experiment showed why a GL render thread does not pay on macOS. It used Apple's multithreaded GL engine (`kCGLCEMPEngine`) behind a client-side shadow of the GL state the engine reads back. With it:
- The game thread's update time fell by ~2 ms.
- But the frame then waited at the swap for the driver thread, so frame time was unchanged.
- `glMultiDrawElements` and every `glGet*` (ImGui's state backup, texture name generation) still synchronised the two threads.

The experiment was removed. The batching decisions that a new backend can reuse are in `Core/AutoBatchPlanner.cs`, which makes no GL calls.

### Caveats
- **Load swamps the comparison.** For about an hour (load 8–12, other agents' gates and benches), the same deterministic Netherreign frame took ~2.3× longer on both sides: compiled 16.8 ms, Chrome 15.9 ms. The main thread's CPU time per frame grew alike, so the process was not waiting; it was running slower. Hence the paired-ratio reporting.
- **No quiet window.** No quiet machine (load < 3) was available after the final changes; the final pairs ran at load 3–7. Single runs vary ±30% with the load of the moment, so read the paired ratios.
- **Chrome's GPU process overlaps GL with JS; the engine does not.** Under contention Chrome degrades less, because its GL work is on another process.

---

## Original audit (2026-10-05): hand ports vs three.js

**Question.** "Since we are running C#, we should be miles ahead of three.js." Are we, and where we are not, why not?

**Short answer.**
- **CPU efficiency: yes.** For the same frame, the C# build burns 1.7–3.3× less CPU time summed over all processes, allocates 20–60× less, and reaches gameplay 1.5–4× sooner.
- **Frame time: only somewhat ahead.** Uncapped, on comparable scenes, C# renders a frame 1.1–1.6× faster (median of interleaved pairs). As shipped, Nova Roma is 2× slower because of a port bug.
- **The game code is not the bottleneck on either side.** The C# frame is dominated by OpenGL driver work and the GPU, which both sides share:
  - Apple's GL is a translation layer over Metal and costs roughly 5–9 µs of main-thread CPU per draw. It runs serially with everything else on one thread.
  - Chrome does the same driver work in its GPU process, in parallel with JavaScript.
  - The engine's render loop also re-does work every frame: the shadow pass, 12+ bloom passes, a full transform walk and the UI restyle.

All numbers: Apple M4 (10 cores), macOS. The machine was shared with other sessions' agents (load average 5–122, median ≈ 20; see *Caveats*).

---

## 1. Method

### Builds and harness
- **C# side.** Everything was measured in a copy: `~/dev/bdv-perf` (rsync of `~/dev/bdv-csharp`). The full diff is `~/dev/bdv-perf/instrumentation.diff`. Nothing in the repo was changed except this file.
  - `BdvEngine/Core/BdvProf.cs` (new) times engine sections every frame with `Stopwatch` and reports medians, means and p95 as JSON. Sections:
    - Update: audio, `Game.Update`, `Scene.Update`, camera.
    - Render: rebake, mesh-renderer collect/cull, shadow pass, draws, post-processing, immediate mode, `OnHud`, ImGui, finish.
    - The gap between frames.
  - It also records:
    - Draw calls and index count (`GLStats`), plus counters added in `Shader.Use` (program switches), `Shader.GetUniformLocation` (one per glUniform call) and `Texture.Bind`.
    - Main-thread CPU time (`clock_gettime(CLOCK_THREAD_CPUTIME_ID)`) and process CPU time.
    - `GC.GetAllocatedBytesForCurrentThread` per frame, total allocated bytes, gen0/1/2 counts, `GC.GetTotalPauseDuration`.
    - Time from process start to the game's "playing" state (hooks in `GameSession.StartPlaying`, NovaRoma `Mode = "playing"`, DarkerBelow `State = "raid"`).
  - Game-level splits come from Stopwatch probes around each game's frame parts (sim, views, HUD update/render, …).
- **Uncapped C#.** The engine hard-codes `VSync = true` (`Core/Engine.cs:170`). In a visible window on this Mac, turning it off does nothing: the compositor still paces at 60 Hz. The first draw into the window framebuffer blocks for about 13 ms waiting for a drawable (measured: frame 16.70 ms, of which only ≈2.5 ms is engine work).
  - The copy therefore adds `BDV_PROF_HEADLESS=1`: a hidden, parked window, an FBO of exactly 1600×900 (`--offscreen --dpr 1`) and no swap.
  - Frame pacing is a fence ring with at most 2 frames in flight, like a swap chain. Time spent waiting for the GPU shows up as `pacewait`/`gap`.
- **TS side.** `~/dev/bdv-perf/ts/bench.mjs` runs Playwright with Chrome 154, headless, flags `--use-angle=metal --enable-gpu --ignore-gpu-blocklist --disable-gpu-vsync --disable-frame-rate-limit`.
  - Viewport 1600×900 at deviceScaleFactor 1.
  - The renderer is confirmed as `ANGLE (Apple, ANGLE Metal Renderer: Apple M4)`, not SwiftShader. Drawing buffer 1600×900, pixelRatio 1.
  - rAF is uncapped: frame intervals as low as 2.3 ms were observed.
  - Instrumentation is page-eval monkeypatching with `performance.now()` around the frame function and its parts, and around `WebGLRenderer.render`. It also reads `renderer.info`.
  - CDP supplies `Performance.getMetrics` (layout/style), `SystemInfo.getProcessInfo` (CPU time per Chrome process), and a `Tracing` pass for GC counts. A heap-delta estimate gives allocations.
- **Builds.** C# is a Release build of each example, run from `bin/Release` directly (`dotnet run` would build Debug; Debug is compared in §5). TS runs from each project's vite dev server: 5200 and 5195 were already up; 5190 was started for this audit and stopped afterwards.

### Scenes
The same seed and quick start on both sides, the default start camera, no input, steady state 5 s after "playing", then 600 frames measured.

| Game | C# | TS | Parity adjustments (both sides unless noted) |
|---|---|---|---|
| Netherreign | `--quick --seed 7` | `?quick=1&seed=7` | none (identical framing, verified by screenshot) |
| Nova Roma | `--quick --seed 1234` | `?quick=1&class=legionary&seed=1234` | "parity" rows: C# art-pixel rounding fixed (see G1); "as shipped" rows: unmodified |
| Darker Below | `--quick crypts --seed 3` | `?quick=lobby`, then `startRaid('crypts')` with `Math.random` pinned so the raid seed is 3 | player HP refilled every frame on both sides (otherwise the idle player dies within seconds and the death camera is measured); "parity" rows: C# light pool 12 slots like TS (shipped C# uses 24, see G2) |

**Sampling.** Interleaved A/B: C# run, TS run, next game, … Rounds came from several sessions (`main`, `parity`, `main2`, `main3`, `main4`), for 11 C#/TS pairs per game. Each table value is the median over runs of each run's per-frame median (frame time) or mean (CPU sections). Ratios are the median of the per-pair ratios. The load average is recorded with every run (`raw/*/r*_cs_*.log`, `load` in the TS JSON).

**GPU time.** Three methods were tried; only the third was trustworthy.
- `GL_TIME_ELAPSED` queries (C#) report spans longer than the frame interval: NovaRoma 5.1 ms GPU against 2.6 ms frames. Unusable on Apple GL.
- `glFinish` waits (5–14 ms) exceed the pipelined frame time, so they are also unusable. Chrome's `gl.finish()` returns in 0.01 ms because it is not a sync, and `EXT_disjoint_timer_query_webgl2` returns spans ≈ the frame interval.
- What worked: an Instruments *Metal System Trace* of the C# process (`xctrace`), plus resolution scaling (DPR 0.5 vs 1) on both sides.
  - Chrome's GPU process does not appear in a system-wide Metal trace, and it exited when xctrace attached, so TS GPU time is not available.

**Profiles.** `dotnet-trace` (`dotnet-sampled-thread-time`, 10 s, steady state, Release) was converted to speedscope and analysed for the main thread (`speedscope_top.py`).
- The sampler suspends threads at GC polls, so 12–17% of samples land in `Thread.PollGCWorker`. That is a profiler artifact and is excluded below.
- Percentages are of main-thread wall time.

---

## 2. Results per game

### Netherreign (top-down battlemap, 144×96 map, ~120 characters)

| Metric | C# (BdvEngine) | TS (three.js r186) |
|---|---|---|
| Uncapped frame, median | **10.96 ms** (91 fps) | **17.1 ms** (58 fps) |
| TS/C# frame ratio, per pair (n = 11) | **1.56×** median (range 0.65–2.02) | |
| Quiet machine (load < 10) | 5.8–6.0 ms | 11.7 ms (2.0×) |
| Frame p95 | 16.8 ms | 23.0 ms |
| Main-thread CPU / frame | 10.96 ms wall (thread CPU 10.64) — the thread is ~100% busy | 15.76 ms JS in `frame()`; plus 0.2 ms style/layout |
| CPU / frame, all processes | **16.2 ms** (5.6 ms off-main: audio master bus, GC, driver) | **48.1 ms** (renderer 28.2 + GPU process 19.2) — 3.3× more |
| CPU split: update | game 2.33 (sim 0.44, views 0.69, VFX 0.05, HUD update 1.28, audio 0.03); `Scene.Update` 1.00 | sim 0.56, views 1.24, VFX 0.06, HUD 0.27 |
| CPU split: render | rebake 0.40, collect/cull 0.60, **shadow pass 2.27**, **draws 2.19**, post (battlemap + bloom) 1.27, HUD render 0.94, ImGui 0.12 | `renderer.render` total **13.45** (traversal, 1464 draws and post, all in JS + WebGL serialization) |
| GPU / frame | **≈5.7 ms** (Metal trace: 458 ms busy/s at ~80 fps; fragment 5.1, vertex 1.2, overlapping); DPR 0.5 → −31% frame on a quiet machine | not measurable; DPR 0.5 → ≈ −35% frame (2 runs, 9.0 and 10.2 ms vs 11.7–18.5) |
| Draw calls | **470** (auto-instancing); 61 program switches, 6.9k glUniform calls, 1.3k texture binds | **1464**; 47 programs |
| Allocation / GC | 18 KB/frame; gen0 15/min, gen1 0, gen2 0; pause 0.8 ms/s | ≈436 KB/frame; 1663 minor + 48 major GC/min; GC 16.5 ms/s |
| Load to "playing" | **2.97 s** from process start (first frame 1.16 s) | 4.56 s from navigation (vite dev, warm cache) |

### Nova Roma (pixel-art town builder, renders at ~536×302 art pixels)

| Metric | C# | TS |
|---|---|---|
| Uncapped frame, parity (rounding fixed) | **2.81 ms** | **3.60 ms** |
| TS/C# per pair (n = 11) | **1.13×** (range 0.50–1.61) | |
| Uncapped frame, **as shipped** (n = 3) | **5.03 ms** — C# renders 2.25× the art pixels and 2.25× the world area (G1) | 2.60 ms (**0.52×**: C# slower) |
| Frame p95 | 5.64 ms | 6.20 ms |
| Main-thread CPU / frame | 3.21 ms (thread CPU 3.07) | 3.43 ms JS |
| CPU / frame, all processes | **4.5 ms** | **12.0 ms** (renderer 4.4 + GPU process 6.6) — 2.8× more |
| CPU split | update: game 0.61 (sim 0.11, render prep 0.29, UI 0.15), scene 0.23. Render: rebake 0.15, collect 0.21, shadow 0.39, draws 0.67, **post (pixel art + bloom) 0.72**, HUD render 0.24, ImGui 0.07 | sim 0.42; `renderer.render` 2.62; HUD < 0.1 |
| GPU | not fill-bound: DPR 0.5 → −11% (the art target barely changes) | — |
| Draw calls | 163; 31 programs, 2.5k glUniform calls, 326 texture binds | 157; 40 programs |
| Allocation / GC | 7.5 KB/frame; gen0 31/min, gen1 22/min, gen2 0 | ≈183 KB/frame; 134 minor GC/min |
| Load to "playing" | **3.01 s** (first frame 1.13 s) | 5.92 s |

### Darker Below (first-person dungeon, forward-lit, Unreal bloom, no shadows)

| Metric | C# | TS |
|---|---|---|
| Uncapped frame, parity (12 lights) | **11.67 ms** | **14.9 ms** |
| TS/C# per pair (n = 11) | **1.12×** (range 1.01–1.53) | |
| As shipped (24-light pool, n = 2) | 11.5 ms, **GPU-bound** (waits 3.6 ms/frame on the GPU fence) | 12.55 ms (1.10×) |
| Frame p95 | 17.6 ms | 24.5 ms |
| Main-thread CPU / frame | 10.66 ms (thread CPU 10.60) | 14.99 ms JS |
| CPU / frame, all processes | **13.8 ms** | **28.0 ms** (renderer 15.3 + GPU process 8.5) — 1.7× more |
| CPU split | update: game 1.20 (sim 0.82, UI 0.34), **`Scene.Update` 2.12**. Render: rebake 0.38, collect 0.43, **draws 5.21**, post 0.53, HUD render 0.53, ImGui 0.16, GPU wait 1.1 | raid update (sim + animation + HUD) 1.49; `composer.render` 13.3 |
| GPU | **fill-bound**: DPR 0.5 → −53% frame (10.2 → 4.8 ms, quiet machine) | DPR 0.5 → 0 to −35% (2 noisy runs: 11.9 and 7.2 ms vs 11.1) |
| Draw calls | 404; 40 programs, 8.4k glUniform calls, 1.2k texture binds | 413; 58 programs |
| Allocation / GC | 9 KB/frame; gen0 5/min, no gen1/gen2 | ≈540 KB/frame; 67 minor GC/min (1.45 GB heap) |
| Load to "playing" | **4.0 s** (first frame 2.27 s) | 16.7 s |

Triangle counts are not comparable: `GLStats` counts indices, including instanced draws once per draw, while three counts triangles × instances.

---

## 3. Where the C# frame goes (profiles, Release, main thread)

| Hot spot (file:line in `src/BdvEngine` unless noted) | Netherreign | Nova Roma | Darker Below |
|---|---|---|---|
| `Mesh.Draw` exclusive — the OpenGL driver inside `glDrawElements` (`3d/Mesh.cs:280-300`) | **27.6%** (12.6% from the shadow pass, 10.6% opaque singles) | **19.8%** | **35.4%** |
| Shadow pass `MeshRenderer.RenderShadowPass` (`Core/MeshRenderer.cs:797`) | **20.6%** inclusive | 8.4% | — (no shadows) |
| Unreal bloom `PostProcess.RunUnrealBloom` (`Graphics/PostFx/PostProcess.cs:329`) | **10.1%** | **21.4%** | 3.7% |
| Transform walk `SimObject.UpdateWalk` (`World/SimObject.cs:259-275`) | 8.5% | 2.1% | **10.5%** |
| Game UI on `BdvEngine.Gui`: restyle, layout, `UiDraw.Flush` (`Gui/Box.cs:204`, `Gui/Root.cs:302`, `Gui/Render/UiDraw.cs:451`) | **15.7%** (update 7.8% incl. `EnsureStyle` 4.2%; render 7.9% incl. `Flush` 7.1%) | 7.6% | 4.6% |
| Per-draw material binding `SurfaceGlsl.BindMaterial` (`Core/SurfaceGlsl.cs:472`) | 2.6% | 2.1% | 4.4% |
| `Shader.Use` (`Gl/Shader.cs:21`) | <1% | 5.5% | 3.1% |
| Light arrays `MeshShader.SetLights` (`Core/MeshShader.cs:177`) | 0.9% | 2.3% | 1.6% |
| Game: simulation and views | `Sim.Step` 3.0%, `GameViews.Update` 2.3% | **`Grass.UpdateTrample` 7.5%** (`Examples/NovaRoma/World/Render/Grass.cs:190`) | `Raid.Update` 5.4% (VFX 2.3%, monsters 1.4%) |
| Waiting for the GPU (fence) | 1% | 2.6% | 6.4% |

**Reading.** The OpenGL calls themselves dominate. `Mesh.Draw` alone is a fifth to a third of the frame. Dividing by draw count gives ≈5 µs per draw in Netherreign and ≈9 µs in Darker Below; the latter includes GPU back-pressure.

The uniform storm is not where the time goes:
- A prototype uniform value cache (`BDV_PROF_UCACHE`) skipped 80% of glUniform calls: 5.8k of 6.9k in Netherreign, 6.8k of 8.5k in Darker Below.
- Frame time did not change measurably (within ±15% noise).
- Apple's GL defers uniform and state uploads to the next draw, so the cost lands in `glDrawElements` whatever the call count.
- What counts is **how many draws there are and how much state changes between them**.

Game logic is small in both languages: C# sim + views is 0.1–1.1 ms per frame, the JS equivalents 0.4–1.8 ms. C# is faster at it, but it is under 15% of the frame.

---

## 4. Why C# is not "miles ahead"

1. **The CPU-heavy part is the graphics driver, and in C# it runs on the game thread.**
   - In Chrome, ANGLE → Metal translation, validation and command encoding run in the GPU process, on other cores. The JS thread only serializes commands.
   - In BdvEngine the same driver work runs synchronously inside `glDraw*` on the main thread, after update and before the next frame.
   - Result: C# uses 1.7–3.3× less total CPU but only gets 1.1–1.6× more frames. Its main thread is ~100% busy (thread CPU ≈ frame time), so the process averages 1.2–1.6 cores. Chrome spreads 1.9–3.3 cores of work over two processes.
2. **Both sides feed the same GPU the same shaders.** The ports are intentionally pixel-faithful: the same battlemap composite, pixel-art outline, Unreal bloom and lighting.
   - Darker Below in C# is fill-bound: DPR 0.5 halves its frame time. Netherreign needs ≈5.7 ms of GPU per frame.
   - The GPU floor is shared, so the CPU advantage cannot show beyond it.
3. **The engine redoes per-frame work three.js-style but without three's compensations:**
   - It re-renders the full shadow map every frame (300 of Netherreign's 470 draws).
   - It runs 12+ FBO-switching bloom passes.
   - It recomputes every node's matrices twice (`UpdateWalk` + `RebakeMatrices`) with Euler composition.
   - It restyles and re-lays out the whole UI every frame.
   - It re-binds full material state (≈20 uniforms + 4–5 textures) per draw.
4. **The ports do more work than the originals in two places:**
   - Nova Roma renders 2.25× the art pixels at 900 px window height, because of banker's rounding.
   - Darker Below lights with 24 pool slots against TS's 12.
5. **How the games are usually run costs more:**
   - `dotnet run` builds Debug: +26–60% CPU per frame (§5).
   - The visible window is always vsync-paced, so the "61–66 vs 37–43 fps" note compared a capped C# window with uncapped TS.

---

## 5. Other measurements

- **Debug vs Release** (quiet machine, interleaved, n = 2 each):

  | Game | Release frame | Debug frame | Note |
  |---|---|---|---|
  | Netherreign | 6.0 ms | 8.4 ms (+40%) | main-thread CPU 7.0 → 8.5 ms; HUD update 0.53 → 1.33 ms; app frame 1.04 → 2.03 ms |
  | Nova Roma | 2.10 ms | 3.33 ms (+59%) | |
  | Darker Below | 10.24 ms | 9.33 ms | GPU-bound, so the frame hides it; CPU wall per frame 6.6 → 9.4 ms (+43%) |
- **Ablations** (C# only, 3 interleaved rounds, loaded machine):
  - Shadows off in Netherreign: **−35% frame**, draws 470 → 173, glUniform 6.9k → 4.5k.
  - Bloom off, HUD off, `DOTNET_TieredPGO=0` and no GL debug context all landed within the noise band (±15–25%). They are not resolvable on this machine.
  - The live host disables TieredPGO (`tools/Live/Live.csproj:23`). No measurable cost here, but that is within noise.
- **Allocations.** These are not a problem in C#: 7–19 KB/frame, 5–31 gen0 per minute, no gen2, 0.4–1.5 ms of GC pause per second. TS allocates 20–60× more and scavenges up to 28 times per second (Netherreign).
- **Off-main-thread CPU in C#.** Process minus main thread is 1.5–5.6 ms per frame. Netherreign's software master bus (`Audio/AudioMasterBus.cs:114`: OpenAL Soft loopback mix + compressor on the output thread) is the largest share. It is not on the critical path, but it competes for cores. Headless Chrome is muted.

---

## 6. Optimizations, ranked

Expected gains are for the scenes above. They are estimates from the profile shares, the ablations and the DPR tests, not from implemented fixes.

### Engine-level

| # | Change | Evidence | Expected gain | Effort |
|---|---|---|---|---|
| E1 | **Stop re-rendering the whole sun shadow map every frame.**<br>• Cache static casters in a depth map that is re-rendered only when the sun or focus moves past a margin.<br>• Blit it each frame and draw only dynamic casters (characters, VFX) on top.<br>• Also stop rebuilding and re-uploading the auto-instance buffers twice per frame (`MeshRenderer.cs:656,757,833`). | Shadows off: −35% frame in Netherreign. Shadow pass is 20.6% of main-thread time and ≈300 of 470 draws (`MeshRenderer.cs:255-261,797-905`). Nova Roma 8.4%. | Netherreign 25–35% frame; Nova Roma 5–10% | M |
| E2 | **Cut draws and state changes, the real per-draw cost.**<br>• Sort opaque draws by program → material → textures → mesh.<br>• Bind material state only when it changes; samplers once at link (`SurfaceGlsl.cs:472-513`).<br>• Stop `BindVertexArray(0)` after every draw (`Mesh.cs:299`).<br>• Cache enable/blend/depth state (`MeshRenderer.cs:476`) and per-unit texture bindings (`Texture.cs:468-474`).<br>• Statically batch immovable meshes per material at load: dungeon tiles and props, village structures, terrain decor. | `Mesh.Draw` exclusive is 20–35% of the frame (≈5–9 µs/draw). The uniform-cache prototype shows call counts alone don't matter; draw and state boundaries do. | Netherreign and Darker Below 10–25% frame | M |
| E3 | **Take GL submission off the game thread** (structural). Either a render thread consuming a per-frame draw packet, or longer term a Metal/WebGPU backend (`Silk.NET.WebGPU` → Metal) instead of deprecated Apple GL. | Main thread ~100% busy; the C# process averages 1.2–1.6 cores against Chrome's 1.9–3.3. Update work (1.2–3.3 ms) could overlap with the 4–7 ms of driver submission. This is the architectural reason three.js keeps up. | Up to 30–40% on CPU-bound frames (thread); more with a lower-overhead API | L / XL |
| E4 | **Cheaper bloom.**<br>• Precompute the 5×22 Gaussian coefficients once and upload them as arrays; today `MathF.Exp` and 110 glUniform calls run every frame (`PostProcess.cs:344-348`).<br>• Fewer passes, e.g. 3 mips or a dual-filter downsample/upsample chain.<br>• Skip the chain when nothing passes the threshold. | `RunUnrealBloom` 21% (Nova Roma), 10% (Netherreign), 4% (Darker Below) of main-thread time. Every pass is an FBO switch, which means a new Metal render pass in Apple's GL. | 0.3–1 ms/frame; Nova Roma ≈10–15% | S–M |
| E5 | **Transform dirty flags.**<br>• Track TRS changes (setters or version stamps), compute local/world once per frame and skip unchanged subtrees.<br>• Today every node is recomposed from Euler angles (3 rotation matrices) in `UpdateWalk` and again in `RebakeMatrices` (`World/SimObject.cs:259-298`, `Utils/Transform.cs:46-55`).<br>• Cache normal matrices and world bounds per node (`MeshRenderer.cs:748,1287`). | `UpdateWalk` 8.5–10.5% of main-thread time; `Scene.Update` 2.1 ms/frame in Darker Below, 1.0 in Netherreign. | 0.5–2 ms/frame | M |
| E6 | **`BdvEngine.Gui`: don't restyle or re-lay out unchanged trees.**<br>• `LayoutPass++` invalidates every box's cache each frame (`Gui/Root.cs:302`, `Gui/Box.cs:204-249`): add dirty flags.<br>• In `UiDraw.Flush` (`Gui/Render/UiDraw.cs:451-505`), bind only used units instead of all 8, drop the `glIsEnabled` queries, and keep a static quad buffer.<br>• Atlas HUD icons and portraits so a frame needs fewer flushes. | Netherreign HUD is 15.7% of the main thread (2.2 ms against TS's 0.27 ms JS + 0.2 ms style/layout); `Flush` alone 7.1%. | Netherreign 1–2 ms/frame (10–15%) | M |
| E7 | **Frame data in a UBO and integer uniform locations.**<br>• Upload lights, fog and shadow once per frame instead of per program switch (`MeshShader.cs:177-215`; the `SetFrame` call sites at `MeshRenderer.cs:348,518,717,743,946,1113,1352`).<br>• Replace string-keyed `SetUniform` lookups (`Gl/Shader.cs:47-62`). | 2.5k–8.4k glUniform calls/frame. The prototype value cache removed 80% of them with no measurable gain on macOS, but this is the prerequisite for cheap per-draw state in E2. | <5% on its own | S–M |
| E8 | **Measurement and defaults.**<br>• Make VSync configurable (it is hard-coded at `Engine.cs:170`; `EngineConfig.TargetFps` is unused).<br>• Only request a debug GL context when asked (`Engine.cs:167`).<br>• Upstream the `BdvProf` section timers and counters (program switches, uniforms, texture binds, GPU fence wait) into the stats overlay.<br>• Make examples default to optimized builds: `-c Release` in docs and tools, or `<Optimize>true</Optimize>` for the engine in Debug. | Debug +26–60% CPU. The visible-window "fps" is always vsync-paced. | 26–60% for anyone using `dotnet run` | S |
| E9 | **Audio master bus cost.** Profile the loopback render + compressor (`Audio/AudioMasterBus.cs:114`). Also `SetListener` bumps the listener version every tick, forcing re-placement of all voices (`Audio/AudioManager.cs:967-974`). | Process CPU exceeds main-thread CPU by 5.6 ms/frame in Netherreign (≈0.5 core). | Frees half a core on loaded machines | S–M |

### Game-level

| # | Change | Evidence | Expected gain | Effort |
|---|---|---|---|---|
| G1 | **Nova Roma art-pixel rounding.** `PixelArtSettings.Layout` uses `MathF.Round` (round-half-to-even) where three uses `Math.round`: at 900 px, 2.5 rounds to 2, not 3. The fix is `MidpointRounding.AwayFromZero` (`Graphics/PostFx/PostFxSettings.cs:277`). This is engine code, but it is a parity bug that shows up in the game. | As shipped: C# 5.03 ms vs TS 2.60 ms (C# **2× slower**), 2.25× the art pixels and visible world. Fixed: C# 2.81 vs TS 3.60. | ≈45% frame at 900 px height, plus visual parity | S |
| G2 | **Darker Below light pool:** 24 slots vs TS's 12 (`Examples/DarkerBelow/Game/LightPool.cs:32`). Return to 12, or cull lights per object/cluster so fragments loop over nearby lights only. | Shipped config is GPU-bound (3.6 ms/frame fence wait) and fill-bound (DPR 0.5 → −53%). Every lit fragment loops over all pool lights; 12 slots also cuts ~1k glUniform calls/frame. | Shifts the bottleneck back to CPU; 10–20% GPU time | S (count) / L (clustered) |
| G3 | **Netherreign HUD update rate.** Throttle `HudImpl.Update` (`Examples/Netherreign/Ui/Hud/HudImpl.cs:388`) and `UiRoot.Step` (`Ui/Core/UiRoot.cs:108`) with the TS 10/4/2/1 Hz accumulators, so `Gui` restyles only when data changed (pairs with E6). | HUD update 1.28 ms/frame vs TS 0.27 ms. | ≈1 ms/frame | S–M |
| G4 | **Nova Roma grass trample.** `UpdateTrample` decays all 16k texels and re-uploads the whole 128² RGBA texture every frame anything is trampled (`Examples/NovaRoma/World/Render/Grass.cs:190-222`). Upload a dirty rectangle, keep a live-texel count, or decay in the shader. | 7.5% of main-thread time. | ≈0.2 ms/frame (≈7%) | S |
| G5 | **Mark static props static** (with E5): dungeon geometry in Darker Below, structures and decor in Netherreign. Merge static props per material (with E2), as the TS versions already do with `mergeGeometries` (32–36 call sites per project). | `Scene.Update` 2.1 ms (Darker Below); 404/470 draws. | 1–2 ms/frame | M |
| G6 | **Small per-frame allocations:** `UpdateLabels` allocates a `List` every frame (`Examples/NovaRoma/Game/GameApp.cs:1533`), plus FPS-box string formatting. These are negligible today; listed only for hygiene. | 7–19 KB/frame total | — | S |

---

## 7. Caveats

- **The machine was not quiet.**
  - Other sessions drove the load average from 5 to 122 (median ≈ 20), and run-to-run spread was ±30–50%.
  - Each C# run was paired with the TS run that followed it about 20 s later. Ratios (TS/C#) are therefore more stable than absolute numbers.
  - On a quiet machine (load < 10) C# Netherreign ran 5.8–6.0 ms against TS 11.7 ms.
  - Effects under ~20% (bloom off, HUD off, PGO, debug context, uniform cache) could not be resolved and are reported as "within noise".
- **The GPU was shared too.** During the Metal trace, another Netherreign instance and two `Live` hosts from other sessions used ≈18% of the GPU.
- **GPU time for TS was not measurable.** C# GPU time was captured once (Netherreign). GL timer queries and `glFinish` are not usable on Apple GL. GPU-boundness elsewhere is inferred from DPR 0.5 runs and fence waits.
- **The disk is almost full.** The Data volume had 0.1–1.6 GB free during the audit, mostly not from this work. A Metal System Trace needs ~0.5 GB of temp space, so further traces were stopped; the ones taken were deleted after export.
- **Scenes drift.** Both sims are seeded alike but diverge over time: AI randomness, and combat around the god-mode player in Darker Below. The scenes are comparable, not identical. Screenshots of both sides are in `raw/main/shot_*`.
- **TS load time is from the vite dev server** (unbundled modules), so it is pessimistic for TS. Frame-time numbers are unaffected.
- **Audio differs.** Headless Chrome runs muted. C# runs its full audio path, including Netherreign's software master bus.
- **TS timer resolution.** `performance.now()` resolution in the page is 0.1 ms, so TS part timings use means.
- **The C# headless mode is a measurement mode.** It uses an FBO, no swap and fence pacing. A visible C# window is vsync-paced at 60 Hz on this Mac regardless of the `VSync` flag.

---

## 8. Raw data and scripts (`~/dev/bdv-perf/`, not in the repo)

- `instrumentation.diff`: every change made to the copy (`BdvProf`, section probes, counters, experiment toggles `BDV_PROF_UCACHE / NOBLOOM / NOSHADOW / NOHUD / ROUNDFIX / GOD`, `BDV_PROF_LIGHTS`).
- `runcs.sh`, `driver.sh`, `expdriver.sh`, `expdriver2.sh`, `profile.sh`, `gputrace*.sh`: the run scripts. `ts/bench.mjs` is the TS harness.
- `agg.py`, `pooled.py`, `tables.py`, `aggexp.py`, `speedscope_top.py`, `gpuparse.py`: the analysis scripts.
- `raw/<set>/r<round>_{cs,ts}_<Game>.json`: per-run results (with `.log` and load averages). `raw/tables.txt` / `raw/tables.json` hold the pooled numbers behind §2. The ablation sets are in `raw/exp`, `raw/exp2` and `raw/exp3` (exp2 was taken at load ≈ 57 and is not used). Profiles are in `raw/prof/*.speedscope.speedscope.json`, the TS GC traces in `raw/trace`.
