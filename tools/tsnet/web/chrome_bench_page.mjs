#!/usr/bin/env node
// Chrome frame time of ANY page (the Chrome side of `tsnet run <game> --bench N`, docs/TSNET.md §10.9): headless Chrome
// (channel 'chrome'), ANGLE Metal, 1600×900 at dpr 1 (--dpr 2: a Retina window), uncapped rAF (--disable-gpu-vsync --disable-frame-rate-limit),
// no input. After the load event + document.fonts.ready and a warm-up (default 5 s), N requestAnimationFrame intervals
// are recorded by a rAF loop of our own; the page's own rAF callbacks are wrapped to time the JS each frame runs.
//
//   node chrome_bench_page.mjs <url> [--runs 3] [--frames 600] [--warmms 5000] [--size 1600x900] [--dpr 1] [--tag name] [--step "js"] [--vt] [--ready 1]
//   (--step: evaluated after the warm-up — e.g. `dbg.clockIn(); dbg.accept(0); dbg.open(0)` — then another warm-up;
//    --vt: under vtime.js, each frame advances 1/60 s of page time — a fixed-step game simulates one step per frame)
//
// Per run: frame interval median / p95 / mean, the page's rAF JS per frame (median / mean), CDP Script / Task / style +
// layout per frame, CPU per Chrome process type, load average. Summary = medians over runs of the per-run values;
// written to results/chrome_bench_page_<tag>.json (tag defaults to the URL's host + path + query, sanitised).
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const PW = process.env.PLAYWRIGHT_CORE || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules/playwright-core/index.mjs';
const { chromium } = await import(PW);

const opt = {};
const pos = [];
const argv = process.argv.slice(2);
for (let i = 0; i < argv.length; i++) {
  if (!argv[i].startsWith('--')) { pos.push(argv[i]); continue; }
  const a = argv[i].slice(2), eq = a.indexOf('=');
  if (eq > 0) opt[a.slice(0, eq)] = a.slice(eq + 1); else opt[a] = argv[i + 1] && !argv[i + 1].startsWith('--') ? argv[++i] : true;
}
const URL_ = pos[0] ?? opt.url;
if (!URL_) { console.error('usage: node chrome_bench_page.mjs <url> [--runs 3] [--frames 600] [--warmms 5000] [--size 1600x900] [--tag name]'); process.exit(2); }
const RUNS = +(opt.runs ?? 3), FRAMES = +(opt.frames ?? 600), WARM = +(opt.warmms ?? 5000);
const [VW, VH] = String(opt.size ?? '1600x900').split('x').map(Number);
const DPR = +(opt.dpr ?? 1);   // devicePixelRatio (the engine's --dpr): the CSS size stays --size, the pixels are × DPR
const TAG = opt.tag ?? URL_.replace(/^https?:\/\//, '').replace(/[^A-Za-z0-9]+/g, '_').replace(/^_|_$/g, '') + (opt.dpr && +opt.dpr !== 1 ? `_dpr${opt.dpr}` : '');
const OUT = path.join(HERE, 'results');
fs.mkdirSync(OUT, { recursive: true });

const FLAGS = ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist', '--disable-gpu-vsync', '--disable-frame-rate-limit',
  '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows'];

// before any page script: time the page's rAF callbacks per frame (a frame = one rAF timestamp)
const INIT = `(() => {
  const raf = window.requestAnimationFrame.bind(window), now = performance.now.bind(performance);
  const B = window.__bench = { js: 0 };
  window.requestAnimationFrame = cb => raf(ts => {
    const t = now();
    try { return cb(ts); } finally { B.js += now() - t; }
  });
  window.__benchRaf = raf;
})();`;
// --vt: the page runs under vtime.js (seeded Math.random, every frame advances 1/60 s of page time, no frame budget):
// a fixed-step game takes one step per frame — the engine's `--vt "seed=1;uuidSeed=0x5eed;start=load;frames=1000000"`
const VT_INIT = opt.vt ? `window.__VT_CFG = ${JSON.stringify({ seed: 1, uuidSeed: 0x5eed, fps: 60, start: 'load', pauseOnPlaying: false, skipLoadingFrames: false, budget: 1e9 })};\n`
  + fs.readFileSync(path.join(HERE, 'vtime.js'), 'utf8') : null;

async function runOnce(i) {
  const browser = await chromium.launch({ channel: 'chrome', headless: true, args: FLAGS });
  const ctx = await browser.newContext({ viewport: { width: VW, height: VH }, deviceScaleFactor: DPR });
  const page = await ctx.newPage();
  await page.routeWebSocket(/./, () => {});           // no Vite HMR reloads mid-run
  const logs = [];
  page.on('console', m => { if (m.type() === 'error' || m.type() === 'warning') logs.push(`[${m.type()}] ${m.text()}`.slice(0, 300)); });
  page.on('pageerror', e => logs.push(`[pageerror] ${e.message}`.slice(0, 300)));
  await page.addInitScript(INIT);
  if (VT_INIT) await page.addInitScript({ content: VT_INIT });
  const cdp = await ctx.newCDPSession(page);
  await cdp.send('Performance.enable');
  const t0 = Date.now();
  await page.goto(URL_, { waitUntil: 'load', timeout: 120000 });
  await page.evaluate(() => document.fonts ? document.fonts.ready.then(() => true) : true);
  // --ready: wait for the page's own `window.__ready` (an asynchronous boot: the engine's `--bench-ready __ready`)
  if (opt.ready) await page.waitForFunction(() => window.__ready === true, null, { timeout: 600000, polling: 250 });
  const loadMs = Date.now() - t0;
  const gpu = await page.evaluate(() => {
    try { const c = document.createElement('canvas'); const gl = c.getContext('webgl2') || c.getContext('webgl'); const d = gl.getExtension('WEBGL_debug_renderer_info'); return d ? gl.getParameter(d.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER); } catch { return null; }
  });
  await page.waitForTimeout(WARM);
  // --step "expr": an action into the measured state (`dbg.open(0)` → the bench view), then another warm-up
  if (opt.step) { await page.evaluate(String(opt.step)).catch(e => logs.push('[step] ' + e.message)); await page.waitForTimeout(WARM); }
  const bcdp = await browser.newBrowserCDPSession();
  const procInfo = async () => { try { return (await bcdp.send('SystemInfo.getProcessInfo')).processInfo; } catch { return []; } };
  const p0 = await procInfo();
  const m0 = await cdp.send('Performance.getMetrics');
  const res = await page.evaluate(frames => new Promise(resolve => {
    const B = window.__bench, raf = window.__benchRaf;
    const rows = [];
    let last = -1, js0 = B.js;
    const tick = ts => {
      // our callback runs among the page's: the page JS of frame k is what accumulated between our ticks
      if (last >= 0) rows.push({ interval: ts - last, js: B.js - js0 });
      js0 = B.js; last = ts;
      if (rows.length < frames) raf(tick);
      else {
        const fin = a => a.filter(x => Number.isFinite(x)).sort((x, y) => x - y);
        const med = a => { const s = fin(a); return s.length ? s[Math.floor(s.length / 2)] : null; };
        const mean = a => { const s = fin(a); return s.length ? s.reduce((x, y) => x + y, 0) / s.length : null; };
        const pct = (a, p) => { const s = fin(a); return s.length ? s[Math.min(s.length - 1, Math.floor(s.length * p))] : null; };
        const iv = rows.map(r => r.interval), js = rows.map(r => r.js);
        resolve({ frames: rows.length, intervalMed: med(iv), intervalP95: pct(iv, 0.95), intervalP99: pct(iv, 0.99), intervalMean: mean(iv),
          jsMed: med(js), jsMean: mean(js), fps: 1000 / mean(iv) });
      }
    };
    raf(tick);
  }), FRAMES);
  const p1 = await procInfo();
  const m1 = await cdp.send('Performance.getMetrics');
  const mm = o => Object.fromEntries(o.metrics.map(x => [x.name, x.value]));
  const a = mm(m0), b = mm(m1), fr = res.frames;
  const cdpm = {};
  for (const k of ['TaskDuration', 'ScriptDuration', 'LayoutDuration', 'RecalcStyleDuration']) if (k in a) cdpm[k] = (b[k] - a[k]) * 1000 / fr;
  const procCpu = {};
  for (const q of p1) { const q0 = p0.find(x => x.id === q.id); procCpu[q.type] = (procCpu[q.type] || 0) + (q.cpuTime - (q0 ? q0.cpuTime : 0)) * 1000 / fr; }
  const result = { run: i, url: URL_, when: new Date().toISOString(), loadavg: os.loadavg().map(x => +x.toFixed(2)), chrome: browser.version(), gpu, loadMs, ...res,
    cdpMsPerFrame: cdpm, procCpuMsPerFrame: procCpu, logs: logs.slice(0, 20) };
  await browser.close();
  return result;
}

const runs = [];
for (let i = 1; i <= RUNS; i++) {
  const r = await runOnce(i);
  runs.push(r);
  console.log(JSON.stringify({ run: i, load: r.loadavg.join(' '), intervalMed: +r.intervalMed.toFixed(3), intervalP95: +r.intervalP95.toFixed(3), jsMed: +r.jsMed.toFixed(3), fps: +r.fps.toFixed(1), gpu: r.gpu }));
}
const med = a => { const s = a.filter(Number.isFinite).sort((x, y) => x - y); return s.length ? (s.length % 2 ? s[(s.length - 1) / 2] : (s[s.length / 2 - 1] + s[s.length / 2]) / 2) : null; };
const r3 = x => Math.round(x * 1000) / 1000;
const pick = f => ({ median: r3(med(runs.map(f))), runs: runs.map(f).map(r3) });
const summary = {
  what: `headless Chrome, uncapped rAF, ${VW}x${VH} dpr ${DPR}, ${WARM} ms warm-up after load + fonts, then ${FRAMES} rAF intervals; median over runs of per-run values (ms)`,
  url: URL_, dpr: DPR, runs: RUNS, frames: FRAMES, warmMs: WARM, chrome: runs[0].chrome, gpu: runs[0].gpu, when: new Date().toISOString(),
  loadavg: runs.map(r => r.loadavg),
  frameIntervalMs: pick(r => r.intervalMed),
  frameIntervalP95Ms: pick(r => r.intervalP95),
  frameIntervalMeanMs: pick(r => r.intervalMean),
  rafJsMsPerFrame: pick(r => r.jsMed),
  rafJsMsPerFrameMean: pick(r => r.jsMean),
  cdpScriptMsPerFrame: pick(r => r.cdpMsPerFrame.ScriptDuration ?? NaN),
  cdpTaskMsPerFrame: pick(r => r.cdpMsPerFrame.TaskDuration ?? NaN),
  styleLayoutMsPerFrame: pick(r => (r.cdpMsPerFrame.RecalcStyleDuration ?? 0) + (r.cdpMsPerFrame.LayoutDuration ?? 0)),
  cpuAllProcessesMsPerFrame: pick(r => Object.values(r.procCpuMsPerFrame).reduce((s, x) => s + x, 0)),
  consoleErrors: [...new Set(runs.flatMap(r => r.logs))].slice(0, 20),
};
fs.writeFileSync(path.join(OUT, `chrome_bench_page_${TAG}.json`), JSON.stringify(summary, null, 1));
console.log(JSON.stringify(summary, null, 1));
