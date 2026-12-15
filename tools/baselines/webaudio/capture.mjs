// Capture Chrome WebAudio reference renders for tools/check_webaudio.cs.
//
//   node tools/baselines/webaudio/capture.mjs [outDir] [--only=name,name] [--delvehold] [--malleus]
//
// Every case (cases.js, and with --delvehold the real Delvehold renders from its dev server on :5205) runs in
// headless Chrome's OfflineAudioContext with tracer.js installed; for each case it writes
//   <name>.json     the traced API calls (ops), Chrome version, output shape
//   <name>.in.f32   float32 data the ops reference (buffer contents, curves, periodic-wave coefficients)
//   <name>.out.f32  Chrome's rendered output, channel-planar float32
// Needs playwright-core (resolved from the threejs-ref harness, like audiofx_chrome_ref.mjs).
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
import zlib from 'zlib';
import { fileURLToPath } from 'url';
const here = path.dirname(fileURLToPath(import.meta.url));
const require = createRequire(process.env.PLAYWRIGHT_FROM || '/Users/brunogiannotti/dev/bdv-eng3/threejs-ref/package.json');
const { chromium } = require('playwright-core');

const args = process.argv.slice(2);
const outDir = args.find(a => !a.startsWith('--')) || path.join(here, 'ref');
const outDirDefault = outDir;
const only = (args.find(a => a.startsWith('--only=')) || '').slice(7).split(',').filter(Boolean);
const withDelvehold = args.includes('--delvehold');
const onlyDelvehold = args.includes('--delvehold-only');
const gzip = !args.includes('--no-gzip');
fs.mkdirSync(outDir, { recursive: true });

const tracer = fs.readFileSync(path.join(here, 'tracer.js'), 'utf8');
const cases = fs.readFileSync(path.join(here, 'cases.js'), 'utf8');
const delve = fs.readFileSync(path.join(here, 'delvehold_cases.js'), 'utf8');
const malleus = fs.readFileSync(path.join(here, 'malleus_cases.js'), 'utf8');
const withMalleus = args.includes('--malleus');

const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--autoplay-policy=no-user-gesture-required'] });
const version = browser.version();

let outDirOverride = null;
function save(name, r) {
  const outDir = outDirOverride ?? outDirDefault;
  const meta = { name, chrome: version, channels: r.channels, length: r.length, sampleRate: r.sampleRate, ops: r.ops, ms: r.ms };
  const w = (file, buf) => gzip ? fs.writeFileSync(path.join(outDir, file + '.gz'), zlib.gzipSync(buf, { level: 9 })) : fs.writeFileSync(path.join(outDir, file), buf);
  w(name + '.json', Buffer.from(JSON.stringify(meta)));
  w(name + '.in.f32', Buffer.from(r.input, 'base64'));
  w(name + '.out.f32', Buffer.from(r.output, 'base64'));
  const kb = (Buffer.from(r.input, 'base64').length + Buffer.from(r.output, 'base64').length) / 1024;
  console.log(`${name.padEnd(28)} ${r.channels}ch × ${r.length} @ ${r.sampleRate}  ops ${String(r.ops.length).padStart(6)}  data ${kb.toFixed(0)} KB  ${r.ms} ms`);
}

async function runAll(page, registry, filter) {
  const names = await page.evaluate((reg) => Object.keys(window[reg]), registry);
  for (const name of names) {
    if (filter.length && !filter.includes(name)) continue;
    const r = await page.evaluate(async ([reg, n]) => {
      const T = window.__waTrace;
      T.reset();
      const t0 = performance.now();
      const buffer = await window[reg][n]();
      const ms = Math.round(performance.now() - t0);
      const d = await T.dump(buffer);
      d.ms = ms;
      return d;
    }, [registry, name]);
    save(name, r);
  }
}

if (!onlyDelvehold && !(withMalleus && only.length && only.every(n => n.startsWith('ml_')))) {
  const page = await browser.newPage();
  page.on('console', m => { if (m.type() === 'error') console.log('[page]', m.text()); });
  await page.addInitScript(tracer);
  await page.addInitScript(cases);
  // a (routed, server-less) localhost page: a secure context, which AudioWorklet needs
  await page.route('http://localhost:5299/**', r => r.fulfill({ body: '<!doctype html><title>webaudio cases</title>', contentType: 'text/html' }));
  await page.goto('http://localhost:5299/');
  await runAll(page, '__waCases', only);
  await page.close();
}

if (withDelvehold || onlyDelvehold) {
  const page = await browser.newPage();
  page.on('console', m => { if (m.type() === 'error' || m.type() === 'warning') console.log('[page]', m.text()); });
  await page.addInitScript(tracer);
  await page.goto('http://localhost:5205/package.json');
  await page.evaluate(delve);
  await page.evaluate(async () => { await window.__waDelveInit(); });
  await runAll(page, '__waDelve', only);
  await page.close();
}
if (withMalleus) {
  // MALLEUS's own audio modules from its dev server (:5240): recipes, zone reverbs, the voice graph
  const page = await browser.newPage();
  page.on('console', m => { if (m.type() === 'error' || m.type() === 'warning') console.log('[page]', m.text()); });
  await page.addInitScript(tracer);
  await page.goto('http://localhost:5240/package.json');
  await page.evaluate(malleus);
  await page.evaluate(async () => { await window.__waMalleusInit(); });
  const out2 = path.join(here, 'malleus');
  fs.mkdirSync(out2, { recursive: true });
  const saveTo = outDir; outDirOverride = out2;
  await runAll(page, '__waMalleus', only);
  outDirOverride = null;
  await page.close();
}
await browser.close();
