#!/usr/bin/env node
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// chrome_shots.mjs — Chrome reference screenshots of the ORIGINAL TS Netherreign for tsnet phase 2
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//
// USAGE (needs the game's vite dev server: cd ~/Desktop/Work/bdv-architect/netherreign && npx vite --port 5200 --strictPort)
//
//   node chrome_shots.mjs                       all scenarios, each captured twice (noise floor), PNG + JSON sidecar
//   node chrome_shots.mjs quick_s7 menu         only these scenarios
//   node chrome_shots.mjs --repeat 1            one capture per scenario (no noise-floor run)
//   node chrome_shots.mjs --frames 90           override the number of virtual frames before the capture
//   node chrome_shots.mjs --keep-toasts         capture without waiting for the HUD toasts to time out (real-time!)
//   node chrome_shots.mjs --headed              watch it
//
// Output: ~/Desktop/Work/bdv-architect/netherreign/shots/tsnet/chrome_<name>.png  (1600×900, dpr 1)
//         ~/Desktop/Work/bdv-architect/netherreign/shots/tsnet/chrome_<name>.json (what was captured, see below)
//         2nd run + its diff heatmap: <scratchpad>/chrome/run2/ ; summary: tools/tsnet/web/results/chrome_shots.json
// Compare an engine capture against a reference with:  node compare.mjs chrome_quick_s7.png cs_quick_s7.png --out d.png
//
// SCENARIOS (each is a fresh page in a fresh browser; same Chrome flags as scripts/shot.mjs / play.mjs:
//            channel 'chrome', --use-angle=metal --enable-gpu --ignore-gpu-blocklist, vsync ON, viewport 1600×900 dpr 1)
//   menu            http://localhost:5200/  — title screen. Time starts once the web fonts are loaded; 120 frames.
//                   The menu ANIMATES: embers (2D canvas, Math.random), the 3D overlord idle (performance.now), CSS
//                   cloud drift (nrDrift 40 s, alternate) — so "settled" = fonts loaded + a fixed virtual frame count.
//   quick_s7        ?quick=1&seed=7 — opening state of gameplay: map at the Portal, zoom 56, Day 1 7:00 AM, paused at
//                   the first playing frame, then 60 frames (1 s of presentation time: idle anims, water, lights).
//                   The Portal's opening VFX (portal_upgrade: 4.2 s pillar/rings + Math.random particles + light flash)
//                   is mid-flight at 1 s — the hardest part to match across engines; hence:
//   quick_s7_calm   the same, 600 frames (10 s): the opening VFX is over; the static world + idle anims + water/wind.
//   quick_s7_day    quick_s7, but after the FIRST playing frame:
//                     `game.settings.noShake = true; dbg.step(6); dbg.focus(92, 42, 56)`   → Day 1 1:00 PM, then 60 frames
//   quick_s7_night  same with dbg.step(16)                                                  → Day 1 11:00 PM, then 60 frames
//                   (92, 42 = centre of Lothmere, the village nearest the Portal, computed in the page; the JSON has the
//                   literal eval string; noShake keeps the camera exactly on the focus point).
//
// THE CAPTURE PROTOCOL (what a second engine must do to reach the same frame; vtime.js has the page side)
//   1. Load the same URL / args (`--quick 1 --seed 7`). Math.random = mulberry32(1) (the game's makeRng(1)), counted;
//      three.js uuids must NOT draw from that stream (Chrome: generateUUID is rewired to its own stream).
//   2. performance.now() and rAF timestamps are VIRTUAL: 0 until the clock starts, then frame k sees k * (1000/60) ms
//      (computed in doubles, not accumulated). Game scenarios: the clock starts with the first frame that BEGINS with
//      game.mode === 'playing'; menu: the first frame after fonts are ready (immediately in an engine with local fonts).
//      Before that: game scenarios run their loading frames at now = 0; the menu renders nothing (frames are held).
//   3. Just before the first rAF callback that runs with game.mode === 'playing': game.sim.world.clock.speedIndex = 0
//      (paused; the sim never advances by itself — the world is the post-generation state, clock 420 min = 7:00 AM).
//   4. Loading frames are not rendered: while game.mode === 'loading' the game's frame() is skipped (the loading screen
//      covers the map; otherwise the real-time-dependent number of loading frames leaks into the Math.random stream).
//   5. Game scenarios: quick_s7 renders 60 frames. day/night render 1 frame, then run the recorded eval string
//      (dbg.step(h) = ceil(h·40) sim.step(1.5) calls; dbg.focus(x, z, zoom) = map.focus.set + cam.setZoom), then 60
//      more frames. Menu: 120 frames.
//   6. Then NO MORE FRAMES are rendered (rAF callbacks are held; the canvases keep the last frame). The harness waits
//      for the HUD toasts to time out (real-time setTimeout 5 s / 6.5 s + 0.45 s; story headlines and floaters are
//      dt-driven and stay), pins CSS animations (finite → finish(), infinite → paused at currentTime 0), screenshots.
//   The sidecar records the checkpoints an engine can assert before comparing pixels: Math.random call counts at the
//   pause / after the eval / at capture, the sim stepHash (same FNV digest as port_integration.ts / C#
//   IntegrationSelfTest.StepHash), clock, camera focus/zoom, counts of chars/objects/structures, DOM toast count.
//   Reference values (Chrome 154, 2026-10-06; Math.random calls, stepHash):
//     every game scenario: 17343 at the pause, stepHash 2295625732 (7:00 AM); quick_s7: 17822 after 60 frames;
//     quick_s7_calm: 18416 after 600 frames; day: 17396 before the eval, 34291 after it, 48585 after 60 frames,
//     stepHash 102259001; night: 17396 / 58393 / 91645, stepHash 2015501192; menu: 17342 at clock start, 17367 after
//     120 frames. (dbg.step itself draws Math.random only in presentation code reacting to sim events: VFX, floaters.)
//
// NOISE FLOOR: two Chrome runs of every scenario are bit-identical (meanAbs 0, max 0). Without this protocol
// (scripts/play.mjs style: real time, sim running, 2 s wait) two runs of ?quick=1&seed=7 differ by meanAbs 0.38,
// max 213, 1.1 % of pixels > 16 (Portal VFX particles, animal anims).
// Frame-time numbers: chrome_bench.mjs (results/chrome_bench_quick_s7*.json). Image diffs: compare.mjs.
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════════════
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { readPng } from './png.mjs';
import { compareImages, writeDiffImage } from './imgdiff.mjs';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const PW = process.env.PLAYWRIGHT_CORE || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules/playwright-core/index.mjs';
const { chromium } = await import(PW);
const BASE = process.env.NR_URL || 'http://localhost:5200';
const SHOTS = process.env.NR_SHOTS || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/shots/tsnet';
const SCRATCH = process.env.NR_SCRATCH || '/private/tmp/claude-501/-Users-brunogiannotti-Desktop-Work-bdv-architect/3b9b0199-27d2-4de8-951a-4c0a3411bfa0/scratchpad/chrome';
const W = 1600, H = 900;

const argv = process.argv.slice(2), opt = {}, names = [];
for (let i = 0; i < argv.length; i++) {
  const a = argv[i];
  if (!a.startsWith('--')) { names.push(a); continue; }
  const k = a.slice(2), eq = k.indexOf('=');
  if (eq > 0) opt[k.slice(0, eq)] = k.slice(eq + 1);
  else if (['headed', 'keep-toasts', 'trace'].includes(k)) opt[k] = true;
  else opt[k] = argv[++i];
}
const REPEAT = +(opt.repeat ?? 2);

// Village focus: computed in the page (nearest village centre to the Portal) and recorded literally.
const VILLAGE_FOCUS = `(() => { const g = window.game, w = g.world, p = w.structures.get(g.sim.player.portalId);
  let best = null, bd = 1e9;
  for (const v of w.villages.values()) { const cx = v.x + v.w / 2, cz = v.y + v.h / 2, d = Math.hypot(cx - p.cx, cz - p.cz); if (d < bd) { bd = d; best = { id: v.id, name: v.name, cx, cz, d }; } }
  return best; })()`;

const SCENARIOS = {
  menu: { url: '/', start: 'fonts', pauseOnPlaying: false, frames: 120 },
  quick_s7: { url: '/?quick=1&seed=7', start: 'playing', frames: 60 },
  quick_s7_calm: { url: '/?quick=1&seed=7', start: 'playing', frames: 600 },
  quick_s7_day: { url: '/?quick=1&seed=7', start: 'playing', pre: 1, hours: 6, frames: 60 },
  quick_s7_night: { url: '/?quick=1&seed=7', start: 'playing', pre: 1, hours: 16, frames: 60 },
};

const VTIME = fs.readFileSync(path.join(HERE, 'vtime.js'), 'utf8');
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function until(page, expr, timeout, what) {
  const t0 = Date.now();
  for (;;) {
    let v = null;
    try { v = await page.evaluate(expr); } catch (e) { if (!/Execution context was destroyed|navigation/i.test(e.message)) throw e; }
    if (v) return v;
    if (Date.now() - t0 > timeout) throw new Error(`timeout (${timeout} ms) waiting for ${what}`);
    await sleep(40);
  }
}

// Page-side state probe (sim digest = port_integration.ts stepHash).
const PROBE = `(() => {
  const vt = window.__vt, g = window.game, out = { vt: { frame: vt.frame, advanced: vt.advanced, now: vt.now, randomCalls: vt.randomCalls, uuidCalls: vt.uuidCalls, marks: vt.marks } };
  out.dom = { toasts: document.querySelectorAll('.toast').length, title: document.title };
  out.fonts = { status: document.fonts.status, loaded: [...new Set([...document.fonts].filter(f => f.status === 'loaded').map(f => f.family.replace(/["']/g, '') + ' ' + f.weight + (f.style !== 'normal' ? ' ' + f.style : '')))].sort() };
  if (g) {
    out.mode = g.mode;
    out.camera = { focus: [g.map.focus.x, g.map.focus.y], zoom: g.map.zoom, zoomTarget: g.cam.zoomTarget, darkness: g.map.look.darkness };
    const w = g.world;
    if (w) {
      let h = 2166136261 >>> 0; const mix = v => { h ^= v >>> 0; h = Math.imul(h, 16777619) >>> 0; };
      for (const c of w.chars.values()) { mix(c.id); mix(Math.round(c.x * 1e6)); mix(Math.round(c.z * 1e6)); mix(c.alive ? 1 : 0); mix(c.task ? c.task.i + 1 : 0); mix(Math.round(c.hp * 1e3)); if (c.needs) mix(Math.round(c.needs.fullness * 1e3)); }
      mix(w.objects.size); mix(w.logs.length); mix(w.structures.size);
      const ck = w.clock;
      out.clock = { minutes: ck.minutes, day: ck.day, label: ck.label(), speedIndex: ck.speedIndex, darkness: ck.darkness(), isNight: ck.isNight() };
      out.world = { w: w.w, h: w.h, chars: w.chars.size, alive: [...w.chars.values()].filter(c => c.alive).length, objects: w.objects.size, structures: w.structures.size, villages: w.villages.size, logs: w.logs.length, stepHash: h >>> 0 };
      out.lastLogs = w.logs.slice(-6).map(l => l.text.replace(/\\[\\[\\w:\\d+\\|([^\\]]+)\\]\\]/g, '$1'));
    }
  }
  const mn = [...document.querySelectorAll('.mn')].find(e => e.offsetParent !== null || getComputedStyle(e).display !== 'none');
  if (mn) out.menu = { tip: mn.querySelector('.mn-tip')?.textContent ?? null, version: mn.querySelector('.mn-ver')?.textContent ?? null, items: [...mn.querySelectorAll('button, .mn-item, li')].map(b => b.textContent.trim()).filter(Boolean).slice(0, 12) };
  out.heldFrames = vt.heldFrames;
  return out;
})()`;

// Pin CSS animations / transitions (finite → end state, infinite → paused at t = 0); returns what was pinned.
const PIN_CSS = `(() => { const out = [];
  for (const a of document.getAnimations()) {
    const t = a.effect && a.effect.getComputedTiming ? a.effect.getComputedTiming() : null;
    const name = a.animationName || a.transitionProperty || a.id || a.constructor.name;
    const tgt = a.effect && a.effect.target ? (a.effect.target.className && typeof a.effect.target.className === 'string' ? a.effect.target.tagName.toLowerCase() + '.' + a.effect.target.className.split(' ')[0] : a.effect.target.tagName?.toLowerCase()) + (a.effect.pseudoElement || '') : '';
    if (t && Number.isFinite(t.endTime)) { a.finish(); out.push(name + ' ' + tgt + ' finished'); }
    else { a.pause(); a.currentTime = 0; out.push(name + ' ' + tgt + ' @0'); }
  }
  return out; })()`;

async function patchThree(page) {
  const info = { patched: 0, url: null };
  await page.route(/\/node_modules\/\.vite\/deps\/three\.module-[^/?]*\.js/, async route => {
    const resp = await route.fetch();
    let body = await resp.text();
    const re = /Math\.random\(\) \* 4294967295/g;
    info.patched += (body.match(re) || []).length;
    info.url = route.request().url();
    body = body.replace(re, '(globalThis.__uuidRandom || Math.random)() * 4294967295');
    await route.fulfill({ response: resp, body });
  });
  return info;
}

async function capture(name, sc, outPng, runIdx) {
  const frames = +(opt.frames ?? sc.frames);
  const cfg = { seed: 1, uuidSeed: 0x5eed, fps: 60, start: sc.start, pauseOnPlaying: sc.pauseOnPlaying ?? true, skipLoadingFrames: true, budget: sc.hours !== undefined ? sc.pre : frames, trace: !!opt.trace };
  const browser = await chromium.launch({ channel: 'chrome', headless: !opt.headed, args: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist'] });
  const ctx = await browser.newContext({ viewport: { width: W, height: H }, deviceScaleFactor: 1 });
  const page = await ctx.newPage();
  await page.routeWebSocket(/./, () => {});                      // no Vite HMR reloads mid-capture
  const three = await patchThree(page);
  const logs = [];
  page.on('console', m => { if (m.type() === 'error' || m.type() === 'warning') logs.push(`[${m.type()}] ${m.text()}`.slice(0, 400)); });
  page.on('pageerror', e => logs.push(`[pageerror] ${e.message}`.slice(0, 400)));
  await page.addInitScript({ content: `window.__VT_CFG = ${JSON.stringify(cfg)};\n${VTIME}` });
  const t0 = Date.now();
  await page.goto(BASE + sc.url, { waitUntil: 'load', timeout: 120000 });
  const evals = [];
  const real = {};
  await until(page, 'window.__vt && window.__vt.running', 120000, 'virtual clock start');
  real.clockStart = Date.now() - t0;
  await until(page, 'window.__vt.settledAt > 0 && window.__vt.frame >= window.__vt.settledAt + 2', 60000, 'first frames');
  let atPause = null, afterEval = null, village = null;
  if (sc.start === 'playing') atPause = await page.evaluate('window.__vt.marks.paused');
  // NR_DUMP=1: the generated world (characters + objects by id) for a divergence hunt against the engine (--vt dump=…)
  if (process.env.NR_DUMP) fs.writeFileSync(path.join(SCRATCH, `dump_${name}.json`), JSON.stringify(await page.evaluate(`(() => { const w = game.world; const f = v => Math.round(v * 1000) / 1000;
    return { ch: [...w.chars.values()].map(c => [c.id, c.creature || c.species, c.name, f(c.x), f(c.z)]), ob: [...w.objects.values()].map(o => [o.id, o.kind, o.tx, o.ty, f(o.ox), f(o.oz)]) }; })()`)));
  if (sc.hours !== undefined) {
    village = await page.evaluate(VILLAGE_FOCUS);
    // noShake: events during the step (combat, explosions) would otherwise jitter map.focus with Math.random over the
    // next frames (game.ts frame(): shake) — a sub-pixel camera offset ruins any pixel comparison.
    // NR_PATCH='js': evaluated just before the eval (instrument the page for a divergence hunt; window.__dbg is dumped)
    if (process.env.NR_PATCH) await page.evaluate(process.env.NR_PATCH);
    const ev = `game.settings.noShake = true; dbg.step(${sc.hours}); dbg.focus(${village.cx}, ${village.cz}, 56)`;
    const ts = Date.now();
    const r = await page.evaluate(`(() => { game.settings.noShake = true; const label = dbg.step(${sc.hours}); dbg.focus(${village.cx}, ${village.cz}, 56); return label; })()`);
    evals.push({ eval: ev, afterFrame: await page.evaluate('window.__vt.advanced'), result: r, realMs: Date.now() - ts });
    afterEval = await page.evaluate(PROBE);
    if (opt.trace) await page.evaluate('window.__vt.startSeq(4000)');
    await page.evaluate(`window.__vt.run(${frames})`);
    await until(page, 'window.__vt.settledAt > 0 && window.__vt.frame >= window.__vt.settledAt + 2', 60000, 'frames after eval');
  }
  real.settled = Date.now() - t0;
  // fonts + images
  await until(page, `document.fonts.status === 'loaded' && [...document.images].every(i => i.complete)`, 30000, 'fonts/images');
  let toastWaitMs = 0;
  if (!opt['keep-toasts']) { const tw = Date.now(); await until(page, `document.querySelectorAll('.toast').length === 0`, 20000, 'toasts to time out'); toastWaitMs = Date.now() - tw; }
  await sleep(100);
  const pinned = await page.evaluate(PIN_CSS);
  // let two more (frozen) frames composite, then capture
  const f0 = await page.evaluate('window.__vt.frame');
  await until(page, `window.__vt.frame >= ${f0 + 3}`, 10000, 'frozen frames');
  const probe = await page.evaluate(PROBE);
  await page.screenshot({ path: outPng });
  // stability while frozen: a second screenshot ~0.5 s later must be identical
  await sleep(500);
  const tmpPng = path.join(SCRATCH, `stab_${name}_${runIdx}.png`);
  await page.screenshot({ path: tmpPng });
  const stab = compareImages(readPng(outPng), readPng(tmpPng));
  const probe2 = await page.evaluate('({ frame: window.__vt.frame, randomCalls: window.__vt.randomCalls, perFrameRandom: window.__vt.perFrameRandom, marks: window.__vt.marks, skipped: window.__vt.skippedLoadingFrames, trace: window.__vt.trace })');
  if (opt.trace && probe2.trace) fs.writeFileSync(path.join(SCRATCH, `trace_${name}_${runIdx}.json`), JSON.stringify(Object.entries(probe2.trace).sort((a, b) => b[1] - a[1]), null, 1));
  if (opt.trace) fs.writeFileSync(path.join(SCRATCH, `perframe_${name}_${runIdx}.json`), JSON.stringify(probe2.perFrameRandom));
  if (process.env.NR_PATCH) fs.writeFileSync(path.join(SCRATCH, `dbg_${name}_${runIdx}.json`), JSON.stringify(await page.evaluate('window.__dbg || null')));
  if (opt.trace) fs.writeFileSync(path.join(SCRATCH, `seq_${name}_${runIdx}.json`), JSON.stringify(await page.evaluate('window.__vt.seq || []'), null, 0));
  const totalFrames = (sc.hours !== undefined ? sc.pre : 0) + frames;
  const settle = probe2.marks['settled' + totalFrames], settlePre = sc.hours !== undefined ? probe2.marks['settled' + sc.pre] : null;
  const frozenFrames = probe2.frame - probe.vt.frame;
  const gpu = await page.evaluate(`(() => { const c = document.querySelector('canvas'); const gl = c && (c.getContext('webgl2') || c.getContext('webgl')); if (!gl) return null; const d = gl.getExtension('WEBGL_debug_renderer_info'); return d ? gl.getParameter(d.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER); })()`).catch(() => null);
  real.total = Date.now() - t0;
  const version = browser.version();
  await browser.close();
  return {
    scenario: name, url: BASE + sc.url, engineArgs: sc.url.includes('quick') ? '--quick 1 --seed 7' : '(none: title menu)',
    viewport: [W, H], dpr: 1, chrome: version, gpu, flags: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist'],
    protocol: { ...cfg, framesAfter: frames, evals, toasts: opt['keep-toasts'] ? 'kept (real-time!)' : 'waited until all .toast elements timed out', cssAnimations: pinned },
    checkpoints: {
      atPause: atPause ? { frame: atPause.frame, randomCalls: atPause.random, uuidCalls: atPause.uuid, gameMinutes: atPause.gameMinutes } : null,
      clockStart: probe.vt.marks.clockStart ? { frame: probe.vt.marks.clockStart.frame, randomCalls: probe.vt.marks.clockStart.random } : null,
      beforeEval: settlePre ? { virtualFrames: settlePre.advanced, randomCalls: settlePre.random } : null,
      afterEval: afterEval ? { randomCalls: afterEval.vt.randomCalls, clock: afterEval.clock, world: afterEval.world } : null,
      atSettle: settle ? { virtualFrames: settle.advanced, nowMs: settle.now, randomCalls: settle.random, uuidCalls: settle.uuid } : null,
      atCapture: { nativeFrames: probe.vt.frame, randomCalls: probe.vt.randomCalls, uuidCalls: probe.vt.uuidCalls, note: 'frames are held after the budget, so this equals atSettle unless something outside rAF drew Math.random' },
      skippedLoadingFrames: probe2.skipped,
    },
    village, state: { mode: probe.mode, clock: probe.clock, camera: probe.camera, world: probe.world, lastLogs: probe.lastLogs, menu: probe.menu, dom: probe.dom },
    fonts: probe.fonts,
    frozen: { framesBetweenShots: frozenFrames, randomCallsWhileFrozen: probe2.randomCalls - probe.vt.randomCalls, secondShotMeanAbs: stab.meanAbs, secondShotMax: stab.max },
    three: { uuidStreamIsolated: three.patched === 4, patchedSites: three.patched },
    perFrameRandomCalls: summarizeRandom(probe2.perFrameRandom),
    realMs: { ...real, toastWait: toastWaitMs },
    console: logs.slice(0, 40), loadavg: os.loadavg().map(x => +x.toFixed(2)), when: new Date().toISOString(),
  };
}

function summarizeRandom(a) {
  if (!a || !a.length) return null;
  const nz = a.map((v, i) => [i + 2, v]).filter(([, v]) => v > 0);
  return { frames: a.length, total: a.reduce((s, v) => s + v, 0), framesWithCalls: nz.length, last10: a.slice(-10) };
}

fs.mkdirSync(SHOTS, { recursive: true });
fs.mkdirSync(path.join(SCRATCH, 'run2'), { recursive: true });
fs.mkdirSync(path.join(HERE, 'results'), { recursive: true });
const list = names.length ? names : Object.keys(SCENARIOS);
const summary = { when: new Date().toISOString(), repeat: REPEAT, chrome: null, scenarios: {} };
for (const name of list) {
  const sc = SCENARIOS[name];
  if (!sc) { console.error('unknown scenario', name, '— known:', Object.keys(SCENARIOS).join(', ')); process.exit(2); }
  const png = path.join(SHOTS, `chrome_${name}.png`);
  const meta = await capture(name, sc, png, 1);
  const runs = [meta];
  if (REPEAT > 1) {
    for (let k = 2; k <= REPEAT; k++) {
      const png2 = path.join(SCRATCH, 'run2', `chrome_${name}_run${k}.png`);
      const m2 = await capture(name, sc, png2, k);
      const A = readPng(png), B = readPng(png2);
      const d = compareImages(A, B);
      writeDiffImage(path.join(SCRATCH, 'run2', `diff_${name}_run${k}.png`), A, B, d, 8, false, 2);
      const { _diff, _rect, ...dj } = d;
      m2.vsRun1 = dj;
      runs.push(m2);
    }
    meta.noiseFloor = runs.slice(1).map(r => ({ ...r.vsRun1, sameRandomCallsAtSettle: r.checkpoints.atSettle?.randomCalls === meta.checkpoints.atSettle?.randomCalls, sameRandomCallsAtPause: r.checkpoints.atPause?.randomCalls === meta.checkpoints.atPause?.randomCalls, sameStepHash: (r.state.world?.stepHash ?? null) === (meta.state.world?.stepHash ?? null) }));
  }
  fs.writeFileSync(path.join(SHOTS, `chrome_${name}.json`), JSON.stringify(meta, null, 1));
  summary.chrome = meta.chrome;
  summary.scenarios[name] = {
    when: meta.when, png, clock: meta.state.clock?.label ?? null, camera: meta.state.camera ?? null, stepHash: meta.state.world?.stepHash ?? null,
    randomCalls: meta.checkpoints.atSettle?.randomCalls ?? null, evals: meta.protocol.evals.map(e => e.eval), noiseFloor: meta.noiseFloor ?? null,
    frozenStable: meta.frozen.secondShotMeanAbs === 0, console: meta.console.length,
  };
  console.log(JSON.stringify({ scenario: name, png, clock: summary.scenarios[name].clock, randomCalls: summary.scenarios[name].randomCalls, stepHash: summary.scenarios[name].stepHash, noise: meta.noiseFloor?.map(n => n.meanAbs) ?? null, frozenStable: summary.scenarios[name].frozenStable, consoleLines: meta.console.length }));
}
// merge into results/chrome_shots.json (one entry per scenario, latest capture wins)
const sumPath = path.join(HERE, 'results', 'chrome_shots.json');
let prev = {};
try { prev = JSON.parse(fs.readFileSync(sumPath, 'utf8')); } catch { /* first run */ }
summary.scenarios = { ...(prev.scenarios ?? {}), ...summary.scenarios };
fs.writeFileSync(sumPath, JSON.stringify(summary, null, 1));
