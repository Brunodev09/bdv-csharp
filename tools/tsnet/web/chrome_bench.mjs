#!/usr/bin/env node
// Chrome frame-time numbers for the ORIGINAL TS Netherreign (`?quick=1&seed=7`), the method of
// docs/audits/performance.md (§1, TS side; harness adapted from docs/audits/perf-kit/ts/bench.mjs):
//   headless Chrome (channel 'chrome'), ANGLE Metal, viewport 1600×900 at dpr 1, uncapped rAF
//   (--disable-gpu-vsync --disable-frame-rate-limit), no input, the sim running at 1× (like a player who just loaded),
//   5 s of steady state after `game.mode === 'playing'`, then 600 frames timed by wrapping `game.frame`.
//
//   node chrome_bench.mjs [--runs 3] [--frames 600] [--warmms 5000] [--url http://localhost:5200/?quick=1&seed=7] [--tag name]
//
// Per run (results/chrome_bench_<tag>_r<i>.json): frame interval (median, mean, p95, p99), `cpu` = JS time inside the
// game's frame() (main thread: sim + views + HUD + three's render() incl. WebGL command serialization), parts, draw
// calls, CDP ScriptDuration/TaskDuration per frame, CPU per Chrome process type, heap, time to playing.
// Summary (results/chrome_bench_<tag>.json): the median over runs of each run's per-frame median.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const PW = process.env.PLAYWRIGHT_CORE || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules/playwright-core/index.mjs';
const { chromium } = await import(PW);

const opt = {};
const argv = process.argv.slice(2);
for (let i = 0; i < argv.length; i++) if (argv[i].startsWith('--')) { const a = argv[i].slice(2), eq = a.indexOf('='); if (eq > 0) opt[a.slice(0, eq)] = a.slice(eq + 1); else opt[a] = argv[i + 1] && !argv[i + 1].startsWith('--') ? argv[++i] : true; }
const RUNS = +(opt.runs ?? 3), FRAMES = +(opt.frames ?? 600), WARM = +(opt.warmms ?? 5000);
// --vt: the deterministic page clock of vtime.js (every frame advances 1/60 s of game time; Math.random seeded) and
// --warmframes N: warm up N frames after 'playing' instead of --warmms — the same stretch of game as the engine's
// `--vt "seed=1;uuidSeed=0x5eed;start=playing;pause=0;frames=1000000" --bench-warm-frames N`
const VT = !!opt.vt, WARMFRAMES = opt.warmframes !== undefined ? +opt.warmframes : -1;
const VTIME = VT ? fs.readFileSync(path.join(HERE, 'vtime.js'), 'utf8') : null;
const URL_ = opt.url ?? 'http://localhost:5200/?quick=1&seed=7';
const TAG = opt.tag ?? 'quick_s7';
const OUT = path.join(HERE, 'results');
fs.mkdirSync(OUT, { recursive: true });

const FLAGS = ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist', '--disable-gpu-vsync', '--disable-frame-rate-limit',
  '--enable-precise-memory-info', '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows'];

const HOOKS = `(() => { const g = window.game; g.cam.edgeScroll = false;
  return { frameObj: g, frameKey: 'frame', renderer: g.map.renderer,
    parts: [[g.sim,'update','sim'], [g.views,'update','views'], [g.views.terrain,'update','terrain'], [g.vfx,'update','vfx'], [g.hud,'update','hud'], [g.map,'render','render'], [g.cam,'update','cam']] }; })()`;

async function runOnce(i) {
  const browser = await chromium.launch({ channel: 'chrome', headless: true, args: FLAGS });
  const ctx = await browser.newContext({ viewport: { width: 1600, height: 900 }, deviceScaleFactor: 1 });
  const page = await ctx.newPage();
  await page.routeWebSocket(/./, () => {});           // no Vite HMR reloads mid-run
  if (VT)
  {
    // three's generateUUID draws from its own stream (as chrome_shots.mjs / chrome_page.mjs do)
    await page.route(/\/deps\/three[^/?]*\.js/, async route => {   // Vite deps under node_modules/.vite or any cacheDir
      const resp = await route.fetch();
      const body = (await resp.text()).replace(/Math\.random\(\) \* 4294967295/g, '(globalThis.__uuidRandom || Math.random)() * 4294967295');
      await route.fulfill({ response: resp, body });
    });
    const cfg = { seed: 1, uuidSeed: 0x5eed, fps: 60, start: 'playing', pauseOnPlaying: false, skipLoadingFrames: true, budget: 1000000 };
    await page.addInitScript({ content: `window.__VT_CFG = ${JSON.stringify(cfg)};\n${VTIME}` });
  }
  const logs = [];
  page.on('console', m => { if (m.type() === 'error' || m.type() === 'warning') logs.push(`[${m.type()}] ${m.text()}`.slice(0, 300)); });
  page.on('pageerror', e => logs.push(`[pageerror] ${e.message}`.slice(0, 300)));
  // navigation → first rAF in which the game is 'playing' (the frame that draws the map; the loading screen is hidden
  // in the same task that sets mode = 'playing')
  await page.addInitScript(`(() => { const chk = () => { try { if (window.game && window.game.mode === 'playing') { window.__readyAt = performance.now(); return; } if (window.game && window.game.mode === 'loading' && window.__loadingAt === undefined) window.__loadingAt = performance.now(); } catch {} requestAnimationFrame(chk); }; requestAnimationFrame(chk);
    document.fonts && document.fonts.ready.then(() => { window.__fontsAt = performance.now(); }); })();`);
  const cdp = await ctx.newCDPSession(page);
  await cdp.send('Performance.enable');
  await page.goto(URL_, { waitUntil: 'load', timeout: 120000 });
  await page.waitForFunction('window.__readyAt !== undefined', null, { timeout: 180000, polling: 50 });
  const load = await page.evaluate(() => {
    const n = performance.getEntriesByType('navigation')[0];
    return { readyAt: window.__readyAt, loadingAt: window.__loadingAt ?? null, fontsAt: window.__fontsAt ?? null, domContentLoaded: n?.domContentLoadedEventEnd, loadEvent: n?.loadEventEnd };
  });
  const gpuInfo = await page.evaluate(`(() => { const r = ${HOOKS}.renderer; const gl = r.getContext(); const dbg = gl.getExtension('WEBGL_debug_renderer_info');
    return { renderer: dbg ? gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER), pixelRatio: r.getPixelRatio(), size: [gl.drawingBufferWidth, gl.drawingBufferHeight] }; })()`);
  if (WARMFRAMES >= 0) await page.evaluate(n => new Promise(res => { let k = 0; const f = () => { if (++k >= n) res(); else requestAnimationFrame(f); }; requestAnimationFrame(f); }), WARMFRAMES);
  else await page.waitForTimeout(WARM);

  const bcdp = await browser.newBrowserCDPSession();
  const procInfo = async () => { try { return (await bcdp.send('SystemInfo.getProcessInfo')).processInfo; } catch { return []; } };
  const p0 = await procInfo();
  const m0 = await cdp.send('Performance.getMetrics');
  const res = await page.evaluate(async ({ hooks, frames }) => {
    const H = eval(hooks);
    const pnow = window.__vt ? window.__vt.realNow : () => performance.now();   // real time (vtime.js virtualises performance.now)
    const B = { rows: [], cur: {}, n: 0, restore: [] };
    const wrap = (obj, key, name) => {
      if (!obj || typeof obj[key] !== 'function') return false;
      const orig = obj[key];
      obj[key] = function (...a) { const t = pnow(); try { return orig.apply(this, a); } finally { B.cur[name] = (B.cur[name] || 0) + pnow() - t; } };
      B.restore.push(() => { obj[key] = orig; });
      return true;
    };
    const wrapped = {};
    for (const [o, k, n] of H.parts) wrapped[n] = wrap(o, k, n);
    const r = H.renderer, info = r.info;
    wrap(r, 'render', 'three.render');
    const mem = () => (performance.memory ? performance.memory.usedJSHeapSize : 0);
    let prevHeap = mem(), allocPos = 0, last = 0;
    const g = window.game, clock0 = g.world.clock.minutes;
    return await new Promise(resolve => {
      const fo = H.frameObj, fk = H.frameKey, orig = fo[fk];
      fo[fk] = function (...a) {
        info.autoReset = false; info.reset();
        const t0 = pnow();
        const ret = orig.apply(this, a);
        const t1 = pnow();
        const h = mem(); if (h > prevHeap) allocPos += h - prevHeap; prevHeap = h;
        B.rows.push({ interval: last ? t0 - last : NaN, cpu: t1 - t0, calls: info.render.calls, tris: info.render.triangles, ...B.cur });
        B.cur = {}; last = t0; B.n++;
        if (B.n >= frames + 1) {
          fo[fk] = orig; for (const f of B.restore) f(); info.autoReset = true;
          const rows = B.rows.slice(1);
          const keys = [...new Set(rows.flatMap(x => Object.keys(x)))];
          const fin = a => a.filter(x => Number.isFinite(x)).sort((x, y) => x - y);
          const med = a => { const s = fin(a); return s.length ? s[Math.floor(s.length / 2)] : null; };
          const mean = a => { const s = fin(a); return s.length ? s.reduce((x, y) => x + y, 0) / s.length : null; };
          const pct = (a, p) => { const s = fin(a); return s.length ? s[Math.min(s.length - 1, Math.floor(s.length * p))] : null; };
          const out = { frames: rows.length, wrapped };
          for (const k of keys) { const col = rows.map(x => x[k] ?? 0); out[k + '.med'] = med(col); out[k + '.mean'] = mean(col); }
          out['interval.p95'] = pct(rows.map(x => x.interval), 0.95); out['interval.p99'] = pct(rows.map(x => x.interval), 0.99);
          out['cpu.p95'] = pct(rows.map(x => x.cpu), 0.95);
          out.allocKBPerFrame = allocPos / rows.length / 1024;
          out.heapMB = mem() / 1048576;
          out.programs = info.programs ? info.programs.length : null;
          out.geometries = info.memory.geometries; out.textures = info.memory.textures;
          out.gameMinutesDuringRun = g.world.clock.minutes - clock0;
          out.chars = g.world.chars.size;
          resolve(out);
        }
        return ret;
      };
    });
  }, { hooks: HOOKS, frames: FRAMES });
  const p1 = await procInfo();
  const m1 = await cdp.send('Performance.getMetrics');
  const mm = o => Object.fromEntries(o.metrics.map(x => [x.name, x.value]));
  const a = mm(m0), b = mm(m1), fr = res.frames;
  const cdpm = {};
  for (const k of ['TaskDuration', 'ScriptDuration', 'LayoutDuration', 'RecalcStyleDuration', 'TaskOtherDuration']) if (k in a) cdpm[k + '.msPerFrame'] = (b[k] - a[k]) * 1000 / fr;
  cdpm.wallSecs = b.Timestamp - a.Timestamp;
  const procCpu = {};
  for (const q of p1) { const q0 = p0.find(x => x.id === q.id); procCpu[q.type] = (procCpu[q.type] || 0) + (q.cpuTime - (q0 ? q0.cpuTime : 0)) * 1000 / fr; }
  cdpm.procCpuMsPerFrame = procCpu;
  const result = { run: i, url: URL_, when: new Date().toISOString(), loadavg: os.loadavg(), chrome: browser.version(), load, gpuInfo, ...res, cdp: cdpm, logs: logs.slice(0, 20) };
  await browser.close();
  return result;
}

const runs = [];
for (let i = 1; i <= RUNS; i++) {
  const r = await runOnce(i);
  fs.writeFileSync(path.join(OUT, `chrome_bench_${TAG}_r${i}.json`), JSON.stringify(r, null, 1));
  runs.push(r);
  console.log(JSON.stringify({ run: i, load1: +r.loadavg[0].toFixed(1), timeToPlayingMs: Math.round(r.load.readyAt), intervalMed: +r['interval.med'].toFixed(2), intervalP95: +r['interval.p95'].toFixed(2), jsMed: +r['cpu.med'].toFixed(2), scriptMsPerFrame: +r.cdp['ScriptDuration.msPerFrame'].toFixed(2), calls: r['calls.med'], gpu: r.gpuInfo.renderer }));
}
const med = a => { const s = a.filter(Number.isFinite).sort((x, y) => x - y); return s.length ? (s.length % 2 ? s[(s.length - 1) / 2] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2) : null; };
const pick = (f) => ({ median: med(runs.map(f)), runs: runs.map(f) });
const r2 = x => Math.round(x * 100) / 100;
const summary = {
  what: 'TS Netherreign ?quick=1&seed=7 in headless Chrome, uncapped, 1600x900 dpr 1, 5 s steady state then 600 frames; values = median over runs of per-run per-frame medians (ms)',
  url: URL_, runs: RUNS, frames: FRAMES, warmMs: WARM, chrome: runs[0].chrome, gpu: runs[0].gpuInfo.renderer, when: new Date().toISOString(),
  loadavg: runs.map(r => r.loadavg.map(x => +x.toFixed(2))),
  frameIntervalMs: pick(r => r2(r['interval.med'])),
  frameIntervalP95Ms: pick(r => r2(r['interval.p95'])),
  jsMsPerFrame_gameFrame: pick(r => r2(r['cpu.med'])),
  jsMsPerFrame_gameFrame_mean: pick(r => r2(r['cpu.mean'])),
  threeRenderMs: pick(r => r2(r['three.render.mean'])),
  partsMeanMs: Object.fromEntries(['sim', 'views', 'terrain', 'vfx', 'hud', 'render', 'cam'].map(k => [k, med(runs.map(r => r[k + '.mean'])) !== null ? r2(med(runs.map(r => r[k + '.mean']))) : null])),
  cdpScriptMsPerFrame: pick(r => r2(r.cdp['ScriptDuration.msPerFrame'])),
  cdpTaskMsPerFrame: pick(r => r2(r.cdp['TaskDuration.msPerFrame'])),
  styleLayoutMsPerFrame: pick(r => r2((r.cdp['RecalcStyleDuration.msPerFrame'] ?? 0) + (r.cdp['LayoutDuration.msPerFrame'] ?? 0))),
  cpuAllProcessesMsPerFrame: pick(r => r2(Object.values(r.cdp.procCpuMsPerFrame).reduce((s, x) => s + x, 0))),
  drawCalls: pick(r => r['calls.med']),
  timeToPlayingMs: pick(r => Math.round(r.load.readyAt)),
  timeToLoadingStartMs: pick(r => r.load.loadingAt === null ? null : Math.round(r.load.loadingAt)),
  allocKBPerFrame: pick(r => Math.round(r.allocKBPerFrame)),
  consoleErrors: [...new Set(runs.flatMap(r => r.logs))].slice(0, 20),
};
fs.writeFileSync(path.join(OUT, `chrome_bench_${TAG}.json`), JSON.stringify(summary, null, 1));
console.log(JSON.stringify(summary, null, 1));
