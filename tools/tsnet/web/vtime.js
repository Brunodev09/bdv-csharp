// Page side of the Chrome capture protocol (injected by chrome_shots.mjs with page.addInitScript, before any page
// script runs; configured through window.__VT_CFG). It makes a frame of the original TS game a pure function of
// (URL, seed, number of rendered frames) so that a second engine running the same code can reproduce it:
//
//  1. Frame gating + virtual time. performance.now() and the rAF timestamp return VT.now. Once the clock has started,
//     the page renders EXACTLY `budget` animation frames: frame k (1-based) sees now = k*1000/fps (computed, not
//     accumulated). After that, rAF callbacks are HELD (not run, kept queued) until the harness asks for more frames
//     (VT.run(n)); the canvases keep showing frame `budget`, so the screenshot does not depend on how long the
//     harness waits. Holding instead of rendering dt = 0 frames matters: some presentation code advances per FRAME,
//     not per dt (menu embers drift x += sin(p)*0.0006 per frame; VFX rate() draws Math.random every frame; the nature
//     far-LOD prebuild builds 2 geometries per frame).
//     start = 'playing': the clock starts with the first frame that begins with window.game.mode === 'playing'.
//                        Before it, frames run normally with now = 0 (the loading screen needs rAF to progress).
//     start = 'fonts':   the clock starts with the first frame after document.fonts is loaded and the document is
//                        complete; frames before it are held (title menu: nothing is drawn until the fonts are in).
//     start = 'load':    the clock starts with the first frame.
//     start = 'ready':   the clock starts with the first frame; the `budget` frames are counted from the first frame
//                        that begins with window.__ready set (the page's "booted" flag: an async boot that takes more
//                        or fewer frames — module loading in Chrome — does not shift the captured state).
//     Date.now() (unless cfg.dateNow = an epoch: then it is that + now), setTimeout/setInterval and CSS animations
//     stay on real time (chrome_shots.mjs neutralises them:
//     toasts are waited out, CSS animations are finished / pinned at t = 0).
//     vtimers = 1 (opt-in): once the clock runs, setTimeout / setInterval are on the virtual clock too — a timer due at
//     or before a frame's `now` runs at that frame's start, before its animation-frame callbacks (due order, then
//     creation order; each followed by a microtask turn), like the engine's JsTimers under `--vt`. Timers created before
//     the clock starts stay on real time (loading, font waits).
//     vaudio = 1 (opt-in): AudioContext.currentTime follows the virtual clock (whole 128-frame quanta), as the engine's
//     `--vt "…;vaudio=1"` renders its contexts on the page's frames.
//  2. Math.random() is mulberry32(seed) (the game's own makeRng), counted in VT.randomCalls.
//     three.js's MathUtils.generateUUID is rewired (by chrome_shots.mjs, in the served three module) to
//     globalThis.__uuidRandom, a separate mulberry32(uuidSeed) stream, so the game's stream only sees the game's calls.
//  3. Pause on playing: just before the first rAF callback that runs with game.mode === 'playing', the game clock is
//     paused (game.sim.world.clock.speedIndex = 0) so the simulation stays at its post-generation state
//     (Day 1 7:00 AM) until the harness steps it (dbg.step).
//  4. Loading frames are skipped: while game.mode === 'loading' the game's frame() is not run (the map is hidden by
//     the loading screen). Otherwise their number (real-time dependent) would leak into the state: active VFX draw
//     Math.random every frame even at dt = 0, which shifts every later draw.
(() => {
  const CFG = Object.assign({ seed: 1, uuidSeed: 0x5eed, fps: 60, start: 'playing', pauseOnPlaying: true, skipLoadingFrames: true, budget: 0 }, window.__VT_CFG || {});
  const mulberry = seed => {
    let a = (seed >>> 0) || 0x9e3779b9;
    return () => {
      a = (a + 0x6d2b79f5) | 0;
      let t = Math.imul(a ^ (a >>> 15), 1 | a);
      t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
      return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
  };
  const rnd = mulberry(CFG.seed), urnd = mulberry(CFG.uuidSeed);
  const realNow = performance.now.bind(performance);
  const realRaf = window.requestAnimationFrame.bind(window);
  const realCaf = window.cancelAnimationFrame.bind(window);
  const STEP = 1000 / CFG.fps;

  const VT = {
    cfg: CFG, now: 0, running: CFG.start === 'load' || CFG.start === 'ready', budget: CFG.start === 'ready' ? Infinity : CFG.budget, advanced: 0, holding: CFG.start === 'fonts',
    frame: 0, lastTs: -1, settledAt: -1, randomCalls: 0, uuidCalls: 0, paused: false, marks: {},
    skippedLoadingFrames: 0, heldFrames: 0, perFrameRandom: [], trace: CFG.trace ? {} : null, realNow,
    /** render n more frames (then hold again); settledAt is set at the first frame start after the last of them */
    run(n) { this.budget = this.advanced + n; this.settledAt = -1; return this.budget; },
    /** with trace: record the call site of each of the next n Math.random calls, in order (diff against the engine's) */
    startSeq(n) { this.seq = []; this.seqMax = n; return n; },
    mark(name, extra) { this.marks[name] = Object.assign({ frame: this.frame, advanced: this.advanced, now: this.now, random: this.randomCalls, uuid: this.uuidCalls, real: realNow() }, extra || {}); return this.marks[name]; },
  };
  window.__vt = VT;
  Math.random = () => {
    VT.randomCalls++;
    if (VT.trace) {
      const k = new Error().stack.split('\n').slice(2, 5).map(x => x.trim().replace(/\?v=[0-9a-f]+/, '').replace(/^at /, '').replace(location.origin, '')).join(' < ');
      VT.trace[k] = (VT.trace[k] || 0) + 1;
      if (VT.seq && VT.seq.length < VT.seqMax) VT.seq.push(VT.frame + ' ' + k);   // ordered call sites (startSeq)
    }
    return rnd();
  };
  globalThis.__uuidRandom = () => { VT.uuidCalls++; return urnd(); };
  performance.now = () => VT.now;
  // opt-in dateNow=<epoch ms>: Date.now() on the virtual clock too (games seeding runs from the wall clock)
  if (CFG.dateNow !== undefined) { const base = +CFG.dateNow; Date.now = () => Math.floor(base + VT.now); }

  // virtual timers (cfg.vtimers): see 1.
  const VQ = [];
  let vtid = 1 << 29;
  if (CFG.vtimers) {
    const realST = window.setTimeout.bind(window), realCT = window.clearTimeout.bind(window);
    const realSI = window.setInterval.bind(window), realCI = window.clearInterval.bind(window);
    const add = (fn, ms, args, every) => { const id = ++vtid; VQ.push({ id, due: VT.now + Math.max(0, +ms || 0), fn, args, every }); return id; };
    window.setTimeout = (fn, ms, ...args) => VT.running && typeof fn === 'function' ? add(fn, ms, args, -1) : realST(fn, ms, ...args);
    window.setInterval = (fn, ms, ...args) => VT.running && typeof fn === 'function' ? add(fn, ms, args, Math.max(1, +ms || 0)) : realSI(fn, ms, ...args);
    const clear = id => { const i = VQ.findIndex(t => t.id === id); if (i >= 0) VQ.splice(i, 1); };
    window.clearTimeout = id => (id > (1 << 29) ? clear(id) : realCT(id));
    window.clearInterval = id => (id > (1 << 29) ? clear(id) : realCI(id));
  }
  async function runVirtualTimers() {
    for (;;) {
      let k = -1;
      for (let i = 0; i < VQ.length; i++) if (VQ[i].due <= VT.now && (k < 0 || VQ[i].due < VQ[k].due)) k = i;
      if (k < 0) return;
      const t = VQ[k];
      if (t.every > 0) t.due += t.every; else VQ.splice(k, 1);
      try { t.fn(...t.args); } catch (e) { setTimeout(() => { throw e; }); }
      await Promise.resolve();
    }
  }
  // vaudio = 1 (opt-in): AudioContext.currentTime is the virtual clock in whole 128-frame render quanta (the engine's
  // `vaudio=1` renders its contexts up to the virtual time each frame) — audio schedulers (lookahead note scheduling)
  // then see the same times on both sides
  if (CFG.vaudio && window.BaseAudioContext) {
    const desc = Object.getOwnPropertyDescriptor(BaseAudioContext.prototype, 'currentTime');
    Object.defineProperty(BaseAudioContext.prototype, 'currentTime', {
      configurable: true, enumerable: desc ? desc.enumerable : true,
      get() { if (window.OfflineAudioContext && this instanceof OfflineAudioContext) return desc.get.call(this); const sr = this.sampleRate; return Math.floor(VT.now / 1000 * sr / 128) * 128 / sr; },
    });
  }
  let randAtFrame = 0;
  function gameOf() { try { return window.game; } catch { return undefined; } }
  function pauseIfPlaying() {
    if (!CFG.pauseOnPlaying || VT.paused) return;
    const g = gameOf();
    if (g && g.mode === 'playing' && g.sim && g.sim.world) {
      g.sim.world.clock.speedIndex = 0;
      VT.paused = true;
      VT.mark('paused', { gameMinutes: g.sim.world.clock.minutes });
    }
  }
  function frameStart() {
    VT.frame++;
    if (!VT.holding) { if (VT.frame > 1 && VT.perFrameRandom.length < 4000) VT.perFrameRandom.push(VT.randomCalls - randAtFrame); }
    randAtFrame = VT.randomCalls;
    if (!VT.running) {
      if (CFG.start === 'playing') { const g = gameOf(); if (g && g.mode === 'playing') { pauseIfPlaying(); VT.running = true; VT.mark('clockStart'); } }
      else if (CFG.start === 'fonts') { if (document.fonts && document.fonts.status === 'loaded' && document.readyState === 'complete') { VT.running = true; VT.mark('clockStart'); } }
    }
    if (!VT.running) { VT.holding = CFG.start === 'fonts'; if (VT.holding) VT.heldFrames++; return; }
    if (CFG.start === 'ready' && VT.budget === Infinity && window.__ready) { VT.budget = VT.advanced + CFG.budget; VT.mark('clockStart'); }
    if (VT.advanced < VT.budget) {
      VT.holding = false;
      VT.advanced++;
      VT.now = VT.advanced * STEP;          // frame k sees exactly k*1000/fps
    } else {
      if (VT.settledAt < 0) { VT.settledAt = VT.frame; VT.mark('settled' + VT.advanced); }   // state after frame `budget`
      VT.holding = true;
      VT.heldFrames++;
    }
  }
  // skip the game's frame() while loading (see 4.)
  let game_;
  Object.defineProperty(window, 'game', {
    configurable: true, enumerable: true, get() { return game_; },
    set(g) {
      game_ = g;
      if (CFG.skipLoadingFrames && g && typeof g.frame === 'function') {
        const orig = g.frame;
        g.frame = function () { if (this.mode === 'loading') { VT.skippedLoadingFrames++; return; } return orig.apply(this, arguments); };
      }
    },
  });
  // rAF: one native request per page request; while holding, the callback re-queues itself for the next native frame
  // (so callbacks keep their order, and a held frame still counts in VT.frame).
  let seq = 0;
  const native = new Map();
  let timersDone = Promise.resolve();
  window.requestAnimationFrame = cb => {
    const id = ++seq;
    const tick = ts => {
      if (ts !== VT.lastTs) { VT.lastTs = ts; frameStart(); if (CFG.vtimers && !VT.holding && VQ.length) timersDone = runVirtualTimers(); else timersDone = null; }
      if (VT.holding) { native.set(id, realRaf(tick)); return; }
      native.delete(id);
      // (virtual timers due this frame run first, each followed by a microtask turn)
      if (timersDone) { timersDone.then(() => { pauseIfPlaying(); cb(VT.now); }); return; }
      pauseIfPlaying();
      cb(VT.now);
    };
    native.set(id, realRaf(tick));
    return id;
  };
  window.cancelAnimationFrame = id => { const n = native.get(id); if (n !== undefined) { realCaf(n); native.delete(id); } };
})();
