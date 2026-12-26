// TS/three.js side of the perf audit. Headless Chrome on the GPU (ANGLE Metal), uncapped.
// usage: node bench.mjs <netherreign|novaroma|darkerbelow> <out.json> [--warmms=5000] [--frames=600] [--gpu] [--finish] [--trace] [--headed]
const { chromium } = await import(`${process.env.HOME}/Desktop/Work/bdv-architect/netherreign/node_modules/playwright-core/index.mjs`);
import fs from 'fs';
import os from 'os';

const args = process.argv.slice(2);
const game = args[0], out = args[1];
const opt = Object.fromEntries(args.slice(2).filter(a => a.startsWith('--')).map(a => { const i = a.indexOf('='); return i < 0 ? [a.slice(2), true] : [a.slice(2, i), a.slice(i + 1)]; }));
const W = +(opt.w || 1600), H = +(opt.h || 900);
const warmMs = +(opt.warmms || 5000), frames = +(opt.frames || 600);

// --- per-game hooks (strings evaluated in the page) ---
const GAMES = {
  netherreign: {
    url: 'http://localhost:5200/?quick=1&seed=7',
    ready: `window.game && window.game.mode === 'playing'`,
    // returns { frameObj, frameKey, renderer, parts: [[obj,key,name],...] }
    hooks: `(() => { const g = window.game; g.cam.edgeScroll = false;
      return { frameObj: g, frameKey: 'frame', renderer: g.map.renderer, resetInfo: true,
        parts: [[g.sim,'update','sim'], [g.views,'update','views'], [g.views.terrain,'update','terrain'], [g.vfx,'update','vfx'], [g.hud,'update','hud'], [g.map,'render','render'], [g.cam,'update','cam']] }; })()`,
  },
  novaroma: {
    url: 'http://localhost:5195/?quick=1&class=legionary&seed=1234',
    ready: `window.game && window.game.mode === 'playing'`,
    hooks: `(() => { const g = window.game;
      return { frameObj: g, frameKey: 'frame', renderer: g.renderer,
        parts: [[g,'update','sim'], [g,'updateCamera','cam'], [g,'render','render'], [g.pixel,'render','render.pixel'], [g.views,'hud','hud.views'], [g.ui,'setHud','hud.set'], [g,'updateLabels','hud.labels'], [g.ui,'update','hud.ui'], [g.audio ?? {}, 'update', 'audio']] }; })()`,
  },
  darkerbelow: {
    url: 'http://localhost:5190/?quick=lobby',
    // seed 3: floor(3.5e-9 * 1e9) = 3, read synchronously by startRaid
    start: `(() => { const g = window.__game; const r = Math.random; Math.random = () => 3.5e-9; try { g.startRaid('crypts', false); } finally { Math.random = r; } return true; })()`,
    preReady: `window.__game && window.__game.state === 'lobby' && window.__ready === true`,
    ready: `window.__ready === true && window.__game && window.__game.state === 'raid' && !!window.__game.raidInst`,
    god: `(() => { const r = window.__game.raidInst; const u = r.update; r.update = function (dt) { if (this.player) this.player.hp = this.player.maxHp; return u.call(this, dt); }; return true; })()`,
    hooks: `(() => { const g = window.__game;
      return { frameObj: g, frameKey: 'loop', renderer: g.engine.renderer, raf: true,
        parts: [[g.raidInst,'update','sim'], [g.raidInst,'updateHud','hud'], [g.audio,'update','audio'], [g.engine,'render','render']] }; })()`,
  },
};
const G = GAMES[game];
if (!G) { console.error('unknown game', game); process.exit(2); }

const flags = ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist', '--disable-gpu-vsync', '--disable-frame-rate-limit',
  '--enable-precise-memory-info', '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows'];
if (opt.nogpusandbox) flags.push('--disable-gpu-sandbox');
const browser = await chromium.launch({ channel: 'chrome', headless: !opt.headed, args: flags });
const ctx = await browser.newContext({ viewport: { width: W, height: H }, deviceScaleFactor: +(opt.dpr || 1) });
const page = await ctx.newPage();
await page.routeWebSocket(/./, () => {});
const logs = [];
page.on('console', m => { if (m.type() === 'error') logs.push(`[${m.type()}] ${m.text()}`.slice(0, 300)); });
page.on('pageerror', e => logs.push(`[pageerror] ${e.message}`.slice(0, 300)));
// record the time the game first reaches its ready state (relative to navigation start)
await page.addInitScript(`(() => { const chk = () => { try { if (${G.ready}) { window.__readyAt = performance.now(); return; } } catch {} requestAnimationFrame(chk); }; requestAnimationFrame(chk); })();`);
const cdp = await ctx.newCDPSession(page);
await cdp.send('Performance.enable');

const tNav = Date.now();
await page.goto(G.url, { waitUntil: 'load', timeout: 120000 });
if (G.start) {
  await page.waitForFunction(G.preReady, null, { timeout: 120000, polling: 50 });
  await page.evaluate(G.start);
}
await page.waitForFunction(`window.__readyAt !== undefined`, null, { timeout: 180000, polling: 50 });
const loadInfo = await page.evaluate(() => ({ readyAt: window.__readyAt, nav: performance.timing.navigationStart }));
const gpuInfo = await page.evaluate(`(() => { const r = ${G.hooks}.renderer; const gl = r.getContext(); const dbg = gl.getExtension('WEBGL_debug_renderer_info');
  return { renderer: dbg ? gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) : gl.getParameter(gl.RENDERER), version: gl.getParameter(gl.VERSION), timerExt: !!gl.getExtension('EXT_disjoint_timer_query_webgl2'), pixelRatio: r.getPixelRatio(), size: [gl.drawingBufferWidth, gl.drawingBufferHeight] }; })()`);
if (G.god && opt.god) await page.evaluate(G.god);
await page.waitForTimeout(warmMs);

const bcdp = await browser.newBrowserCDPSession();
const procInfo = async () => { try { const r = await bcdp.send('SystemInfo.getProcessInfo'); return r.processInfo; } catch (e) { return []; } };
const p0 = await procInfo();
const m0 = await cdp.send('Performance.getMetrics');
if (opt.trace) await cdp.send('Tracing.start', { categories: 'devtools.timeline,v8,disabled-by-default-v8.gc', transferMode: 'ReportEvents' });
const traceEvents = [];
cdp.on('Tracing.dataCollected', e => { for (const ev of e.value) traceEvents.push(ev); });

const res = await page.evaluate(async ({ hooks, frames, gpu, finish }) => {
  const H = eval(hooks);
  const B = { rows: [], cur: {}, n: 0 };
  const wrap = (obj, key, name) => {
    if (!obj || typeof obj[key] !== 'function') return false;
    const orig = obj[key];
    obj[key] = function (...a) { const t = performance.now(); try { return orig.apply(this, a); } finally { B.cur[name] = (B.cur[name] || 0) + performance.now() - t; } };
    B.restore = B.restore || []; B.restore.push(() => { obj[key] = orig; });
    return true;
  };
  const wrapped = {};
  for (const [o, k, n] of H.parts) wrapped[n] = wrap(o, k, n);
  const r = H.renderer;
  wrap(r, 'render', 'three.render');
  const gl = r.getContext();
  const tq = gpu ? gl.getExtension('EXT_disjoint_timer_query_webgl2') : null;
  const pendingQ = [];
  let last = 0;
  const mem = () => (performance.memory ? performance.memory.usedJSHeapSize : 0);
  let prevHeap = mem(), allocPos = 0;
  const info = r.info;
  return await new Promise(resolve => {
    const fo = H.frameObj, fk = H.frameKey, orig = fo[fk];
    fo[fk] = function (...a) {
      if (H.resetInfo) { info.autoReset = false; info.reset(); }
      const t0 = performance.now();
      const q = tq ? gl.createQuery() : null;
      if (q) gl.beginQuery(tq.TIME_ELAPSED_EXT, q);
      const ret = orig.apply(this, a);
      if (q) { gl.endQuery(tq.TIME_ELAPSED_EXT); pendingQ.push([q, B.n]); }
      let tf = 0;
      if (finish) { const f0 = performance.now(); gl.finish(); tf = performance.now() - f0; }
      const t1 = performance.now();
      const h = mem(); if (h > prevHeap) allocPos += h - prevHeap; prevHeap = h;
      const row = { interval: last ? t0 - last : NaN, cpu: t1 - t0 - tf, finish: tf, calls: info.render.calls, tris: info.render.triangles, ...B.cur, gpu: NaN };
      if (window.game && typeof window.game.drawCalls === 'number') { row.calls = window.game.drawCalls; row.tris = window.game.drawTris; }
      B.rows.push(row); B.cur = {}; last = t0; B.n++;
      // resolve finished GPU queries
      while (pendingQ.length && gl.getQueryParameter(pendingQ[0][0], gl.QUERY_RESULT_AVAILABLE)) {
        const [qq, idx] = pendingQ.shift();
        if (!gl.getParameter(tq.GPU_DISJOINT_EXT)) B.rows[idx].gpu = gl.getQueryParameter(qq, gl.QUERY_RESULT) / 1e6;
        gl.deleteQuery(qq);
      }
      if (B.n >= frames + 1) {
        fo[fk] = orig; for (const f of B.restore) f();
        const rows = B.rows.slice(1);
        const keys = [...new Set(rows.flatMap(r => Object.keys(r)))];
        const med = a => { const s = a.filter(x => Number.isFinite(x)).sort((x, y) => x - y); return s.length ? s[Math.floor(s.length / 2)] : null; };
        const mean = a => { const s = a.filter(x => Number.isFinite(x)); return s.length ? s.reduce((x, y) => x + y, 0) / s.length : null; };
        const pct = (a, p) => { const s = a.filter(x => Number.isFinite(x)).sort((x, y) => x - y); return s.length ? s[Math.min(s.length - 1, Math.floor(s.length * p))] : null; };
        const out = { frames: rows.length, wrapped };
        for (const k of keys) { const col = rows.map(r => r[k] ?? 0); out[k + '.med'] = med(col); out[k + '.mean'] = mean(col); }
        out['interval.p95'] = pct(rows.map(r => r.interval), 0.95); out['interval.p99'] = pct(rows.map(r => r.interval), 0.99);
        out.allocKBPerFrame = allocPos / rows.length / 1024;
        out.heapMB = mem() / 1048576;
        out.programs = info.programs ? info.programs.length : null;
        out.geometries = info.memory.geometries; out.textures = info.memory.textures;
        if (H.resetInfo) info.autoReset = true;
        resolve(out);
        return ret;
      }
      return ret;
    };
  });
}, { hooks: G.hooks, frames, gpu: !!opt.gpu, finish: !!opt.finish });

let gc = null;
if (opt.trace) {
  const done = new Promise(r => cdp.once('Tracing.tracingComplete', r));
  await cdp.send('Tracing.end'); await done;
  const pick = n => traceEvents.filter(e => e.name === n && e.ph === 'X');
  const sum = a => a.reduce((s, e) => s + (e.dur || 0), 0) / 1000;
  const minor = pick('MinorGC'), major = pick('MajorGC');
  const ts = traceEvents.filter(e => e.ts).map(e => e.ts);
  const spanS = (Math.max(...ts) - Math.min(...ts)) / 1e6;
  gc = { traceSecs: spanS, minorGC: minor.length, majorGC: major.length, minorPerMin: minor.length / spanS * 60, majorPerMin: major.length / spanS * 60, minorMs: sum(minor), majorMs: sum(major),
    layoutMs: sum(pick('Layout')), styleMs: sum(pick('UpdateLayoutTree')), paintMs: sum(pick('Paint')), gpuTaskMs: sum(pick('GPUTask')),
    names: Object.entries(traceEvents.filter(e => e.ph === 'X').reduce((m, e) => { m[e.name] = (m[e.name] || 0) + (e.dur || 0) / 1000; return m; }, {})).sort((a, b) => b[1] - a[1]).slice(0, 40) };
}
const p1 = await procInfo();
const m1 = await cdp.send('Performance.getMetrics');
const mm = o => Object.fromEntries(o.metrics.map(x => [x.name, x.value]));
const a = mm(m0), b = mm(m1);
const fr = res.frames;
const cdpm = {};
for (const k of ['TaskDuration', 'ScriptDuration', 'LayoutDuration', 'RecalcStyleDuration', 'TaskOtherDuration', 'Frames']) if (k in a) cdpm[k + (k === 'Frames' ? '' : '.msPerFrame')] = k === 'Frames' ? b[k] - a[k] : (b[k] - a[k]) * 1000 / fr;
cdpm.wallSecs = b.Timestamp - a.Timestamp;
// CPU time per frame by Chrome process type (all processes of this browser instance)
const procCpu = {};
for (const q of p1) { const q0 = p0.find(x => x.id === q.id); const d = q.cpuTime - (q0 ? q0.cpuTime : 0); procCpu[q.type] = (procCpu[q.type] || 0) + d * 1000 / fr; }
cdpm.procCpuMsPerFrame = procCpu;
const result = { game, when: new Date().toISOString(), load: os.loadavg(), loadMs: loadInfo.readyAt, gpuInfo, ...res, cdp: cdpm, gc, logs: logs.slice(0, 10) };
fs.writeFileSync(out, JSON.stringify(result, null, 1));
console.log(JSON.stringify({ game, loadMs: Math.round(loadInfo.readyAt), interval: res['interval.med'], cpu: res['cpu.med'], gpu: res['gpu.med'], calls: res['calls.med'], gpuInfo: gpuInfo.renderer, timer: gpuInfo.timerExt }));
if (opt.shot) await page.screenshot({ path: opt.shot });
if (opt.hold) {
  await page.evaluate(() => { window.__fc = 0; const f = () => { window.__fc++; requestAnimationFrame(f); }; requestAnimationFrame(f); });
  console.log('PIDS ' + JSON.stringify(p1.map(q => ({ type: q.type, id: q.id }))));
  const h0 = Date.now();
  for (let i = 0; i < +opt.hold / 1000; i++) { await new Promise(r => setTimeout(r, 1000)); const fc = await page.evaluate(() => { const n = window.__fc; window.__fc = 0; return n; }); console.log(`[tick] ${new Date().toISOString()} fps ${fc}`); }
}
await browser.close();
