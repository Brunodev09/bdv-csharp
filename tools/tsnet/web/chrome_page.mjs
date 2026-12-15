#!/usr/bin/env node
// chrome_page.mjs — a deterministic Chrome screenshot of any web page (the vtime.js protocol of chrome_shots.mjs without
// the Netherreign-specific steps), for comparing a tsnet build of a TS game (`tsnet run … --vt "start=fonts;frames=N"`).
//
//   node chrome_page.mjs <url> <out.png> [--frames 120] [--start fonts|load|playing] [--size 1600x900] [--seed 1]
//                         [--settle 1500]   (ms of real time after the last frame: timers / CSS transitions finish)
//                         [--eval "expr"]   (evaluated after the frames; its JSON value is printed as "eval")
//                         [--pre N --step "expr"]   (N frames, the expression, then --frames more: the engine's pre / eval)
//                         [--datenow 1700000000000] (Date.now() = that epoch + the virtual clock: the engine's dateNow=)
//                         [--vtimers 1]     (setTimeout / setInterval on the virtual clock once it runs: vtime.js 1.)
//                         [--trace 1]       (Math.random call sites counted: `--eval "JSON.stringify(__vt.trace)"`)
//                         [--vaudio 1]      (AudioContext.currentTime on the virtual clock: the engine's `vaudio=1`)
//                         [--input "150:keydown KeyD; 175:keyup KeyD; 220:key KeyK; 300:click 640 360; 400:eval dbg.kill()"]
//                                           (trusted Playwright input after that many clock frames, before the next one —
//                                            the engine's `--vt "…;input=150:keydown KeyD,175:keyup KeyD,…"`; `eval` runs a
//                                            game action there, its value printed in "inputEvals")
//                         [--state f.json]  (the profile's localStorage + IndexedDB loaded from / saved to the file: save → load)
//                         [--ls f.json]     (localStorage in the engine's BDV_LOCALSTORAGE format, loaded and written back)
//
// Chrome 154 headless with GPU (ANGLE Metal), dpr 1. Math.random = mulberry32(seed); performance.now / rAF on the virtual
// clock; exactly `frames` animation frames after the clock starts, then rAF callbacks are held. CSS animations / transitions
// are pinned as chrome_shots.mjs does (finite → end state, infinite → t = 0), three.js's generateUUID draws from its own
// stream (the served Vite dep is rewritten), Vite's HMR socket is blocked. Prints a JSON line: randomCalls, marks, console.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const PW = process.env.PLAYWRIGHT_CORE || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules/playwright-core/index.mjs';
const { chromium } = await import(PW);

const args = process.argv.slice(2);
const url = args[0], out = args[1];
if (!url || !out) { console.error('usage: node chrome_page.mjs <url> <out.png> [--frames N] [--start fonts|load|playing] [--size WxH] [--seed N] [--settle ms]'); process.exit(2); }
const opt = { frames: 120, start: 'fonts', size: '1600x900', seed: 1, settle: 1500, eval: '', step: '', pre: 1, datenow: 0, vtimers: 0, vaudio: 0, input: '', trace: 0, state: '', ls: '' };
for (let i = 2; i < args.length; i++) {
  const k = args[i].replace(/^--/, '');
  if (k in opt) opt[k] = typeof opt[k] === 'number' ? +args[++i] : args[++i];
}
const [W, H] = opt.size.split('x').map(Number);
const VTIME = fs.readFileSync(path.join(HERE, 'vtime.js'), 'utf8');
// --input: frame → actions (the run stops at each such frame, the input goes in, the run continues)
const inputs = new Map();
for (const part of String(opt.input).split(';').map(x => x.trim()).filter(Boolean)) {
  const c = part.indexOf(':'); const f = +part.slice(0, c);
  if (!(c > 0) || !Number.isFinite(f)) { console.error('chrome_page: bad --input step ' + part); continue; }
  if (!inputs.has(f)) inputs.set(f, []);
  inputs.get(f).push(part.slice(c + 1).trim());
}
const inputFrames = [...inputs.keys()].filter(f => f < opt.frames).sort((a, b) => a - b);
const cfg = { seed: opt.seed, uuidSeed: 0x5eed, fps: 60, start: opt.start, pauseOnPlaying: opt.start === 'playing', skipLoadingFrames: opt.start === 'playing', budget: opt.step ? opt.pre : inputFrames.length ? inputFrames[0] : opt.frames, ...(opt.datenow ? { dateNow: opt.datenow } : {}), ...(opt.vtimers ? { vtimers: 1 } : {}), ...(opt.trace ? { trace: 1 } : {}), ...(opt.vaudio ? { vaudio: 1 } : {}) };

const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist'] });
// --state file.json: the browser profile's storage (localStorage + IndexedDB, Playwright's storageState) is loaded from the
// file when it exists and written back at the end — save in one run, load in the next (the engine: `storage=1`)
const ctx = await browser.newContext({ viewport: { width: W, height: H }, deviceScaleFactor: 1, ...(opt.state && fs.existsSync(opt.state) ? { storageState: opt.state } : {}) });
const page = await ctx.newPage();
// --ls file.json: localStorage in the engine's format ({"key": "value"}, BDV_LOCALSTORAGE): the page starts with it and it is
// written back at the end — a save made by the engine loads in Chrome and the other way round
if (opt.ls) {
  const seed = fs.existsSync(opt.ls) ? JSON.parse(fs.readFileSync(opt.ls, 'utf8')) : {};
  await page.addInitScript({ content: `if (window.top === window && !window.__lsSeeded) { window.__lsSeeded = 1; try { localStorage.clear(); for (const [k, v] of Object.entries(${JSON.stringify(seed)})) localStorage.setItem(k, v); } catch (e) {} }` });
}
const consoleLines = [];
page.on('console', m => consoleLines.push(`[${m.type()}] ${m.text()}`.slice(0, 300)));
page.on('pageerror', e => consoleLines.push(`[pageerror] ${e.message}`.slice(0, 300)));
await page.routeWebSocket(/./, () => {});
const three = { patched: 0 };
await page.route(/\/deps\/three[^/?]*\.js/, async route => {   // Vite deps under node_modules/.vite or any cacheDir
  const resp = await route.fetch();
  let body = await resp.text();
  const re = /Math\.random\(\) \* 4294967295/g;
  three.patched += (body.match(re) || []).length;
  await route.fulfill({ response: resp, body: body.replace(re, '(globalThis.__uuidRandom || Math.random)() * 4294967295') });
});
await page.addInitScript({ content: `window.__VT_CFG = ${JSON.stringify(cfg)};\n${VTIME}` });
await page.goto(url, { waitUntil: 'load' });
const until = async (expr, ms, what) => {
  const t0 = Date.now();
  while (Date.now() - t0 < ms) { if (await page.evaluate(expr).catch(() => false)) return; await new Promise(r => setTimeout(r, 50)); }
  throw new Error('timed out waiting for ' + what);
};
await until('window.__vt && window.__vt.running', 120000, 'virtual clock start');
await until('window.__vt.settledAt > 0 && window.__vt.frame >= window.__vt.settledAt + 2', 120000, 'frames');
const inputEvals = [];
for (let i = 0; i < inputFrames.length; i++) {
  for (const a of inputs.get(inputFrames[i])) {
    const [name, ...args] = a.split(/\s+/);
    if (name === 'keydown') await page.keyboard.down(args[0]);
    else if (name === 'keyup') await page.keyboard.up(args[0]);
    else if (name === 'key') await page.keyboard.press(args[0]);
    else if (name === 'click') await page.mouse.click(+args[0], +args[1], { button: ['left', 'middle', 'right'][+(args[2] ?? 0)] });
    else if (name === 'pointer') { await page.mouse.move(+args[0], +args[1]); if (args[2] === 'down') await page.mouse.down(); else if (args[2] === 'up') await page.mouse.up(); }
    else if (name === 'eval') {   // a game action at this frame (the engine's `input=400:eval dbg.kill()`)
      const expr = a.slice(4).trim();
      // (not awaited when it returns a promise — `dbg.sleep()` settles only after later frames; the engine's runner prints
      // a promise when it settles, without holding the frames either)
      const v = await page.evaluate(e => { const r = (0, eval)(e); return r && typeof r.then === 'function' ? '(promise)' : r; }, expr).catch(e => 'threw ' + e.message);
      inputEvals.push(`${inputFrames[i]}: ${expr} → ${typeof v === 'object' ? JSON.stringify(v) : String(v)}`);
    }
    else console.error('chrome_page: unknown input action ' + a);
  }
  const next = i + 1 < inputFrames.length ? inputFrames[i + 1] : opt.frames;
  await page.evaluate(`window.__vt.run(${next - inputFrames[i]})`);
  await until('window.__vt.settledAt > 0 && window.__vt.frame >= window.__vt.settledAt + 2', 300000, 'frames after input');
}
// --pre N --step "expr": N frames, then the expression (game actions: `dbg.expedition('veil')`), then --frames more —
// the engine's `--vt "…;pre=N;frames=M;eval=expr"`
let stepOut;
if (opt.step) {
  stepOut = await page.evaluate(opt.step).catch(e => 'threw ' + e.message);
  await page.evaluate(`window.__vt.run(${opt.frames})`);
  await until('window.__vt.settledAt > 0 && window.__vt.frame >= window.__vt.settledAt + 2', 300000, 'frames after the step');
}
await page.evaluate(`document.getAnimations().forEach(a => { try {
  const t = a.effect && a.effect.getComputedTiming ? a.effect.getComputedTiming() : null;
  if (t && Number.isFinite(t.endTime)) a.finish(); else { a.pause(); a.currentTime = 0; } } catch {} });
  document.querySelectorAll('svg').forEach(s => { try { s.pauseAnimations(); s.setCurrentTime(0); } catch {} })`);   // SMIL at 0 s (the engine: DOM.settleAnimations)
await new Promise(r => setTimeout(r, opt.settle));
await page.screenshot({ path: out });
const vt = await page.evaluate('({ randomCalls: window.__vt.randomCalls, frame: window.__vt.frame, marks: window.__vt.marks })');
// --eval "expr": evaluated in the page after the frames (e.g. a debug summary to diff with the engine's `--vt "…;eval=…"`)
const evalOut = opt.eval ? await page.evaluate(opt.eval).catch(e => 'threw ' + e.message) : undefined;
console.log(JSON.stringify({ url, out, frames: opt.frames, start: opt.start, randomCalls: vt.randomCalls, uuidPatched: three.patched, marks: Object.fromEntries(Object.entries(vt.marks).map(([k, v]) => [k, v.random])), console: consoleLines.slice(0, 20), ...(opt.step ? { step: typeof stepOut === 'object' ? JSON.stringify(stepOut) : String(stepOut) } : {}), ...(inputEvals.length ? { inputEvals } : {}), ...(opt.eval ? { eval: evalOut } : {}) }));
if (opt.ls) fs.writeFileSync(opt.ls, JSON.stringify(await page.evaluate('Object.fromEntries(Array.from({ length: localStorage.length }, (_, i) => [localStorage.key(i), localStorage.getItem(localStorage.key(i))]))')));
if (opt.state) await ctx.storageState({ path: opt.state, indexedDB: true });
await browser.close();
