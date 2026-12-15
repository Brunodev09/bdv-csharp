# The GPU timeline on Apple / wgpu (`[wyrdmark-gpuprof]`, 2026-11-27)

How to see what a frame really costs on the GPU — every pass, every gap, adding up to the frame — on macOS with WebGPU
(wgpu-native on Metal); what the WYRDMARK board's frame is made of; how to A/B on a shared GPU.

## Why the old numbers did not add up

- **Instruments is not available on this machine.** macOS 27.2's AMFI refuses to load Xcode 26.0's `DTServiceHub`
  ("disallowed without correct com.apple.private.amfi.version-restriction entitlement version"), so
  `xctrace record --template 'Metal System Trace'` fails with "Error connecting to DTServiceHub" (also outside the sandbox).
  A newer Xcode fixes it (a download: the user's call). The engine now measures the same thing itself (below).
- **Compute timestamps were the previous frame's.** When every timestamp readback was in flight at a frame's end, the
  resolve slid to the next submit — the middle of the next frame, right behind the froxel-fog dispatch. On Metal a
  `resolveCounters` blit does not wait for a compute encoder's counters, so the fog's slots were copied before the GPU wrote
  them and held the previous frame's values ("the froxel dispatch shows at t = 0 of a frame"). Fixed: the readback ring
  grows (up to 16) instead of deferring, so a frame's timer resolves at its own end, after the passes that read the compute
  results; the encoders in between no longer go out synchronously either.
- **Frame timers were recycled with slots still in flight** (evicted after 8 frames and reused): a late frame's stamps
  landed in a new frame's timer — spans of 30–43 ms against a 20 ms frame. Fixed: an evicted timer is pooled only once
  nothing of it is being read back.
- **Per-frame attribution cannot add up on a tile GPU.** Frames overlap (the next frame's FFT / cull computes run under
  this frame's post passes) and a render pass's begin stamp (Metal: the start of its vertex stage) comes long before its
  fragments. `gpuPasses` now partitions ONE continuous timeline (below).
- **Unstamped passes**: everything recorded outside the GL context — the InstancePool cull (now routed through the context
  and labelled `gpuinst cull: <pool>`), the MSAA depth blit, colour resolves, texture copies. The command-buffer timeline
  times them.
- **The pass timestamps cost the frame ≈ 0.4 ms** (hearth_noon, in-process toggle, `BDV_BENCH_TOGGLE=timestamps:20`): Metal
  samples counters at each pass's stage boundaries. `BDV_BENCH_GPUTIME=0` benches without them (the Metal timeline still
  times the frame).

## The GPU is shared — measure accordingly

With no game of any agent running, the GPU stays 67–95 % busy (`ioreg -c IOAccelerator` "Device Utilization %"): Chrome's
GPU process renders continuously (20 % CPU; a WebGL page — the WYRDMARK tab / dev hub). On the timeline this shows as a
periodic stall: at hearth_noon the GPU frame intervals alternate **20.5 / 12.3 ms** (frame after frame; also with every
cascade rendered every frame), the slow frames' first render pass stretching by ~8 ms while no command buffer of ours does
anything else. So:
- the process's own GPU cost at hearth_noon is ≈ 12–13 ms (the uncontended frames, `intervalP25`), the mean ≈ 16.5 ms;
- separate runs, even interleaved, compare different contention (the same build measured 10–22 ms at peaks_far within an
  hour). **`BDV_BENCH_TOGGLE=<feature>:<K>`** alternates a feature every K measured frames inside one run and reports both
  states (`toggle`: frame intervals with the frames-in-flight lag removed, and GPU frame intervals from Metal) — both states
  see the same contention. Features: `autoresolve`, `timestamps`.

## `BDV_GPU_PASSES=1` — passes + gaps = the frame (every backend with timestamps)

The bench keeps every resolved pass interval of the measuring window (tagged with the frame that recorded it), sorts them
by end and cuts the timeline at each frame's last pass end. Each stretch is charged to the pass that ends it — from the later
of its begin and the previous end — or to `(gap before X)` when nothing stamped ran. Per frame, passes + gaps = the GPU frame
interval exactly. `gpuPasses`: label → `[median, mean]` ms per frame (the means add up to `gpuPassesFrame.mean`).
[perf-gpu] Every `FullscreenPass.Draw` labels its own pass `pass: <name> <w>x<h>` (the label in force before it is restored
after it), so update-time render-texture chains (MOTHLIGHT's apparitions and fx layer, LATTICE-12's CRT) show pass by pass
instead of all under "frame start".
[perf-gpu] `BDV_WGPU_FRAG_GLSL=<program-name substring | *>` compiles the matching programs' fragment stage through naga's own
GLSL front end instead of shaderc -O0 SPIR-V (an experiment switch, off). Measured on MOTHLIGHT's demon scene (942×530, the
heaviest fragment shader in the port): the same time within noise (12.0 vs 12.1 ms, 13.5 vs 13.9) and the same pixels (max 1) —
the SPIR-V path is not why a shader runs slower than in Chrome; ANGLE's MSL of that scene is ~10 % faster than ours.

## `BDV_MTL_TIMELINE=1` — Metal's command buffers (macOS)

`Rhi/WebGpu/MetalTimeline.cs` swizzles `-[<device's command buffer class> commit]` once (only when the variable is set).
Every committed `MTLCommandBuffer` is retained with its frame, and after completion Metal's own `GPUStartTime` / `GPUEndTime`
are read. wgpu-native v29 gives every pass its own command buffer (plus `(wgpu internal) Pre Pass`, `Transit`,
`PendingWrites` and a trailing `Signal` per submit: 46–56 per frame on the board), so the command buffers time even the
passes Metal writes no counters for. On Apple GPUs the counter timestamps are on the host clock (`sampleTimestamps` cpu ==
gpu), so a stamped pass names its command buffer by equal end time; the others are named after the work the frame recorded
between two stamped passes (`(unstamped before X: pass depth-blit + copy …)`), passes sharing a label by their recorded pass
(`world: opaque grab [compute gtao]`).

Bench JSON `gpuTimeline`: `intervalMean`, `intervalMedian`, `intervalP25` (the GPU's frame interval from command-buffer
ends), `idleMean` (no command buffer of this process on the GPU), `commandBuffersPerFrame`, `byPass`; a `[gpu-timeline]`
table on stdout. `BDV_MTL_TIMELINE_DUMP=N` prints frame N's raw command buffers, recorded ops, pass stamps and the frame
interval sequence. A command buffer "on the GPU" includes time the GPU spends on other processes' work.

## What bounds the WYRDMARK board frame (1600×900, WebGPU, Apple M4, 2026-11-27)

- **The GPU, on every spot.** Main-thread work 1.0–1.7 ms of a 12–24 ms frame, our queue never idle (`idleMean`
  0.00–0.5 ms per frame: no CPU↔GPU bubbles, no submit gaps), the bench presents nothing (no drawable wait); the Metal frame
  interval equals the bench's. Of the GPU frame, a large and varying share is other processes' work (above).
- Render passes run one after another (the next frame's first shadow cascade waits for this frame's post pass); compute
  passes overlap them.
- hearth_noon, an uncontended frame: shadow cascade 0 + one far cascade 0.6 ms, froxel fog 0.7–1.2, **world colour 6.4–7**
  (terrain ≈ 3 ms of it by ablation; vegetation ≈ 0.7, grass ≈ 0.2), MSAA depth blit + grab copies ≈ 1, GTAO + composite +
  the transparent lane (ocean, motes) ≈ 2, post chain ≈ 2.5 (DOF, bloom, shafts, histogram, final), FFT + culls under the
  previous frame's post.
- `--fx msaa=0` takes ≈ 4 ms off noon: the multisampled store, the resolve pass and the depth blit (≈ 200 MB of traffic a
  frame) more than the sample-rate rasterisation.

## What was cut (engine, general)

- **Resolve in the pass** (`RhiGl.SetAutoResolve`, Rhi/Engine/RhiGl.AutoResolve.cs): the frame pipeline's
  `TransparentAfterResolve` world pass gives its multisampled colour target a resolve attachment, so the opaque lane's passes
  resolve as they store and the resolve blit finds the image done — the pass that re-loaded and re-stored every sample
  (46 MB in, 46 MB out) is gone. Pixel-exact (`BDV_AB=autoresolve`: 2 px = the A-vs-A noise, with grass and temporal post
  off); gate rows in `check_pipeline` (`--only autoresolve`). `BDV_AUTO_RESOLVE=0` restores the pass.
- **Depth-only pipelines drop a fragment stage that has no effect** (GpuGlslProgram: no outputs / discard / depth, storage
  or image writes — `DepthShader.SolidFrag`): Metal's depth-only path. Exact by construction; `BDV_DEPTH_NOFRAG=0` keeps it.

## Measured and not done

- Discarding the samples after the in-pass resolve: −0.2 ms at noon, unsafe when a lane splits.
- The cascade receivers' filter (8 gathered taps + 12 % cascade blend) vs three.js r186 CSM + PCFShadowMap (5 taps, no
  blend: what Chrome draws): −0.3 ms at noon; a look decision (look) and a change of every lit program's source (MALLEUS's
  shipped pipeline precache) — not made.
- A solid (no-discard) depth stage for surface-hooked casters that never cut (the terrain's): pixel-exact, no measurable
  gain (the cascades cost 0.45–1 ms each when they run); reverted (it renames MALLEUS's precached shadow programs).
- **InstancePool cull**: 0.09 ms (grass) + 0.16 ms (vegetation) per frame — not a cost. Without an indirect-count draw (wgpu
  on Metal has none) a GPU-compacted dense list still needs the CPU to issue the planned upper bound of draws, so it cannot
  beat the plan-gated runs; a readback-driven plan would drop instances for 2–3 frames when they come into view.

## [wyrdmark-perf-render] More A/B switches (2026-11-28)
`Engine.RegisterBenchToggle(name, flip)` lets a game add its own `BDV_BENCH_TOGGLE` feature. Engine toggles added: `doftiles`,
`foglate`, `regrab`, `aokernel`, `recvcull`, `oceanfull`; WYRDMARK: `groundmarks`, `groundfull`, `csm`. The same names (most)
are `RenderAB` in-frame proofs (`BDV_AB`). The P3 cuts: perfrender.md.
