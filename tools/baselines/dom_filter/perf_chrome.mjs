// Chrome's per-frame cost of MOTHLIGHT's fx filters (the comparison for the dom-filter gate's perf numbers): the desktop
// snapshot with the desk graph and the CRT, its attributes driven every frame exactly like sketches/dom_filter.cs --anim (fx/svg.ts
// drive(): warp scale + tile scroll, tear scale + a new tear map, chromatic split), frames unthrottled (no vsync / frame-rate limit).
// Prints the median / p95 frame interval (rAF to rAF, i.e. main thread + compositor + GPU when the GPU is the bottleneck) and the
// main-thread time of the attribute updates, with the fx on and off (the difference is the filters' cost), plus the GPU-process
// time per frame from a trace (viz / gpu tasks).
//   node tools/baselines/dom_filter/perf_chrome.mjs <page.html> [dpr] [frames] [headed]
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
const require = createRequire('/Users/brunogiannotti/Desktop/Work/bdv-architect/mothlight/');
const { chromium } = require('playwright-core');
const root = path.resolve(path.dirname(new URL(import.meta.url).pathname), '../../..');
const [,, file, dprArg, framesArg, headed] = process.argv;
const dpr = +(dprArg || 1), N = +(framesArg || 300);
const browser = await chromium.launch({ channel: 'chrome', headless: headed !== 'headed',
  args: ['--disable-gpu-vsync', '--disable-frame-rate-limit', '--enable-gpu-rasterization', '--ignore-gpu-blocklist'] });
const ctx = await browser.newContext({ viewport: { width: 1600, height: 900 }, deviceScaleFactor: dpr });
const page = await ctx.newPage();
const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css', '.woff2': 'font/woff2', '.woff': 'font/woff', '.png': 'image/png' };
await page.route('http://bdv.test/**', r => {
  const p = path.join(root, decodeURIComponent(new URL(r.request().url()).pathname));
  if (!fs.existsSync(p)) return r.fulfill({ status: 404, body: '' });
  r.fulfill({ status: 200, contentType: types[path.extname(p)] || 'application/octet-stream', body: fs.readFileSync(p) });
});
await page.goto('http://bdv.test/' + file, { waitUntil: 'load' });
await page.evaluate(() => document.fonts.ready);
const gpu = await page.evaluate(() => { const c = document.createElement('canvas').getContext('webgl'); const d = c && c.getExtension('WEBGL_debug_renderer_info'); return d ? c.getParameter(d.UNMASKED_RENDERER_WEBGL) : 'none'; });
console.log('renderer', gpu);

async function run(fx) {
  return page.evaluate(async ({ fx, N }) => {
    // 16 tear maps (fx/svg.ts makeTearMap)
    function mulberry(a) { return () => { a |= 0; a = a + 0x6D2B79F5 | 0; let t = Math.imul(a ^ a >>> 15, 1 | a); t = t + Math.imul(t ^ t >>> 7, 61 | t) ^ t; return ((t ^ t >>> 14) >>> 0) / 4294967296; }; }
    function tearMap(seed, rows = 240) {
      const c = document.createElement('canvas'); c.width = 2; c.height = rows; const g = c.getContext('2d'); const img = g.createImageData(2, rows);
      const rnd = mulberry(seed * 7919 + 13); const off = new Float32Array(rows); const bands = 2 + Math.floor(rnd() * 5);
      for (let b = 0; b < bands; b++) { const y0 = Math.floor(rnd() * rows), h = 1 + Math.floor(rnd() * rnd() * 34); const o = (rnd() < 0.5 ? -1 : 1) * (0.25 + rnd() * 0.75); for (let y = y0; y < Math.min(rows, y0 + h); y++) off[y] = o * (0.85 + rnd() * 0.15); }
      for (let y = 0; y < rows; y++) for (let x = 0; x < 2; x++) { const j = (y * 2 + x) * 4; img.data[j] = Math.round(127.5 + off[y] * 126); img.data[j + 1] = 128; img.data[j + 2] = 128; img.data[j + 3] = 255; }
      g.putImageData(img, 0, 0); return c.toDataURL('image/png');
    }
    const tears = []; for (let i = 0; i < 16; i++) tears.push(tearMap(i + 1));
    for (const u of tears) { const im = new Image(); im.src = u; await im.decode(); }
    const f = document.getElementById('mlfx-desk'); const kids = [...f.children];
    const wImg = kids[0], wDisp = kids[2], tImg = kids[3], tDisp = kids[4], offR = kids[6], offB = kids[9];
    const root = document.getElementById('ml-root'), desk = document.querySelector('#ml-screen .ml-os-desk');
    root.classList.toggle('crt', fx); desk.style.filter = fx ? 'url(#mlfx-desk)' : '';
    const last = new Map();
    let ping = document.getElementById('__ping');
    if (!ping) { ping = document.createElement('div'); ping.id = '__ping'; ping.style.cssText = 'position:fixed;left:0;top:0;width:1px;height:1px;z-index:2147483647'; document.body.appendChild(ping); }
    const set = (e, k, v) => { const key = k; let r = last.get(e); if (!r) last.set(e, r = {}); if (r[key] === v) return; r[key] = v; e.setAttribute(k, v); };
    const F2 = v => v.toFixed(2);
    const frames = [], attr = [];
    let frame = 0;
    await new Promise(res => {
      let prev = 0;
      const step = (t) => {
        if (prev) frames.push(t - prev);
        prev = t;
        frame++;
        const a0 = performance.now();
        if (fx) {
          ping.style.background = frame & 1 ? '#010101' : '#020202';
          const tt = frame / 60, TILE = 512;
          const warp = 22 + 6 * Math.sin(tt * 5), wx = tt * 44, wy = tt * 27, split = 3 + 2 * Math.sin(tt * 1.3), splitY = 0.5 * Math.sin(tt * 0.9);
          const tear = 60 * (0.75 + 0.25 * Math.sin(tt * 3)), tearIdx = Math.floor(tt * 22);
          set(wDisp, 'scale', F2(warp));
          const ox = ((wx % TILE) + TILE) % TILE, oy = ((wy % TILE) + TILE) % TILE;
          set(wImg, 'x', F2(ox - TILE)); set(wImg, 'y', F2(oy - TILE));
          set(tDisp, 'scale', F2(tear)); set(tImg, 'href', tears[tearIdx % tears.length]);
          set(offR, 'dx', F2(split)); set(offR, 'dy', F2(splitY)); set(offB, 'dx', F2(-split)); set(offB, 'dy', F2(-splitY));
        } else {
          // the same frame production without filters: a 1-px element changes colour (Chrome only draws frames with damage)
          ping.style.background = frame & 1 ? '#010101' : '#020202';
        }
        attr.push(performance.now() - a0);
        if (frame < N + 20) requestAnimationFrame(step); else res();
      };
      requestAnimationFrame(step);
    });
    const s = frames.slice(20).sort((a, b) => a - b), at = attr.slice(20).sort((a, b) => a - b);
    return { median: s[s.length >> 1], p95: s[Math.floor(s.length * 0.95)], attr: at[at.length >> 1] };
  }, { fx, N });
}
async function traced(fx) {
  await browser.startTracing(page, { categories: ['gpu', 'viz', 'cc', 'benchmark'] });
  const r = await run(fx);
  const buf = await browser.stopTracing();
  const ev = JSON.parse(buf.toString()).traceEvents;
  const names = new Map();
  for (const e of ev) if (e.ph === 'M' && e.name === 'thread_name') names.set(e.pid + ':' + e.tid, e.args.name);
  let wait = 0, draws = 0, gpuBusy = 0, paint = 0;
  for (const e of ev) {
    if (e.ph !== 'X' || !e.dur) continue;
    const tn = names.get(e.pid + ':' + e.tid) || '';
    if (tn === 'CrGpuMain' && e.name === 'CALayerTreeCoordinator::ApplyBackpressure::Metal') wait += e.dur / 1000;
    if (tn === 'CrGpuMain' && e.name === 'Scheduler::RunTask') gpuBusy += e.dur / 1000;
    if (tn === 'CrGpuMain' && e.name === 'SkiaOutputSurfaceImplOnGpu::FinishPaintRenderPass') paint += e.dur / 1000;
    if (e.name === 'Display::DrawAndSwap') draws++;
  }
  const n = N + 20;
  return { ...r, wait: wait / n, draws: draws / n, gpuBusy: gpuBusy / n, paint: paint / n };
}
const off = await traced(false);
const on = await traced(true);
const fmt = (x) => `frame median ${x.median.toFixed(3)} ms p95 ${x.p95.toFixed(3)}, ${x.draws.toFixed(2)} draws/frame, GPU-process busy ${x.gpuBusy.toFixed(3)} ms (of which waiting for Metal ${x.wait.toFixed(3)}, recording ${x.paint.toFixed(3)})`;
console.log(`CHROMEPERF dpr ${dpr} frames ${N}\n  fx off: ${fmt(off)}\n  fx on:  ${fmt(on)}; attribute updates ${on.attr.toFixed(3)} ms`);
// Chrome draws a display frame only every 1 / draws rAF callbacks while the filters run: the cost of one filtered frame
console.log(`CHROMEFRAME dpr ${dpr}: ${(on.median / Math.max(on.draws, 1e-3)).toFixed(2)} ms per drawn frame (rAF median ${on.median.toFixed(2)} ms, ${on.draws.toFixed(2)} draws per rAF; without fx ${off.median.toFixed(2)} ms, ${off.draws.toFixed(2)})`);
await browser.close();
