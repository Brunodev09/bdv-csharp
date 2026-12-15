// JavaScript Math reference values from V8 — node's, and headless Chrome's — for BdvEngine.WebAudio.Fdlibm / V8Math.
//
//   node tools/baselines/webaudio/mathref.mjs eval   <in.json> <out.json>    Math.* in this node
//   node tools/baselines/webaudio/mathref.mjs chrome <in.json> <out.json>    Math.* in headless Chrome (playwright-core)
//
// in.json:  { "funcs": [ { "name": "sin", "arity": 1, "args": "<base64 float64 LE, arguments interleaved>" }, … ] }
// out.json: { "engine": "node v25 / V8 14.1 …", "funcs": [ { "name": "sin", "out": "<base64 float64 LE>" }, … ] }
// Names are Math functions, plus "hypot3" (three arguments) and "powop" (the ** operator).
// sketches/fdlibm_vs_v8.cs drives this; tools/baselines/webaudio/math_ref.json is a stored run for the gate.
import fs from 'fs';
import { createRequire } from 'module';

function evaluate(spec) {
  const b64ToF64 = s => {
    const bin = typeof atob === 'function' ? atob(s) : Buffer.from(s, 'base64').toString('binary');
    const u8 = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) u8[i] = bin.charCodeAt(i);
    return new Float64Array(u8.buffer);
  };
  const f64ToB64 = a => {
    const u8 = new Uint8Array(a.buffer);
    let s = '';
    for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode.apply(null, u8.subarray(i, i + 0x8000));
    return typeof btoa === 'function' ? btoa(s) : Buffer.from(s, 'binary').toString('base64');
  };
  const out = [];
  for (const f of spec.funcs) {
    const a = b64ToF64(f.args);
    const n = a.length / f.arity;
    const o = new Float64Array(n);
    const fn = f.name === 'hypot3' ? (x, y, z) => Math.hypot(x, y, z)
             : f.name === 'powop' ? (x, y) => x ** y
             : Math[f.name];
    if (f.arity === 1) for (let i = 0; i < n; i++) o[i] = fn(a[i]);
    else if (f.arity === 2) for (let i = 0; i < n; i++) o[i] = fn(a[2 * i], a[2 * i + 1]);
    else for (let i = 0; i < n; i++) o[i] = fn(a[3 * i], a[3 * i + 1], a[3 * i + 2]);
    out.push({ name: f.name, out: f64ToB64(o) });
  }
  return out;
}

const [mode, inFile, outFile] = process.argv.slice(2);
const spec = JSON.parse(fs.readFileSync(inFile, 'utf8'));
if (mode === 'eval') {
  const funcs = evaluate(spec);
  fs.writeFileSync(outFile, JSON.stringify({ engine: `node ${process.version} / V8 ${process.versions.v8}`, funcs }));
} else if (mode === 'chrome') {
  const require = createRequire(process.env.PLAYWRIGHT_FROM || '/Users/brunogiannotti/dev/bdv-eng3/threejs-ref/package.json');
  const { chromium } = require('playwright-core');
  const browser = await chromium.launch({ channel: 'chrome', headless: true });
  const page = await browser.newPage();
  await page.goto('about:blank');
  const funcs = await page.evaluate(`(${evaluate.toString()})(${JSON.stringify(spec)})`);
  const ua = await page.evaluate('navigator.userAgent');
  await browser.close();
  fs.writeFileSync(outFile, JSON.stringify({ engine: `Chrome ${browser.version()} (${ua})`, funcs }));
} else {
  console.error('usage: mathref.mjs eval|chrome <in.json> <out.json>');
  process.exit(2);
}
