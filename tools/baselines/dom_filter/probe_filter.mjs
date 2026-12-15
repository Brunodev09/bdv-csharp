// Chrome half of the dom-filter gate (tools/check_dom_filter.cs). Serves the repo root at http://bdv.test/ (pages, images and
// fonts load the same files the engine reads), opens a page at a device pixel ratio, optionally runs an action module,
// prints rects and screenshots (device pixels).
//   node tools/baselines/dom_filter/probe_filter.mjs <page.html (repo-relative)> [out.png] [WxH] [dpr] [actions.mjs]
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
const require = createRequire('/Users/brunogiannotti/Desktop/Work/bdv-architect/mothlight/');
const { chromium } = require('playwright-core');
const root = path.resolve(path.dirname(new URL(import.meta.url).pathname), '../../..');
const [,, file, out, wh, dprArg, actions] = process.argv;
const [w, h] = (wh || '1000x700').split('x').map(Number);
const dpr = +(dprArg || 1);
const browser = await chromium.launch({ channel: 'chrome', headless: true });
const page = await browser.newPage({ viewport: { width: w, height: h }, deviceScaleFactor: dpr });
page.on('console', m => console.log('[console]', m.text()));
page.on('pageerror', e => console.error('[pageerror]', e.message));
const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.woff2': 'font/woff2', '.woff': 'font/woff', '.ttf': 'font/ttf', '.png': 'image/png', '.jpg': 'image/jpeg', '.svg': 'image/svg+xml', '.js': 'text/javascript', '.mjs': 'text/javascript' };
await page.route('http://bdv.test/**', r => {
  const p = path.join(root, decodeURIComponent(new URL(r.request().url()).pathname));
  if (!fs.existsSync(p)) return r.fulfill({ status: 404, body: '' });
  r.fulfill({ status: 200, contentType: types[path.extname(p)] || 'application/octet-stream', body: fs.readFileSync(p) });
});
await page.goto('http://bdv.test/' + file, { waitUntil: 'load' });
await page.evaluate(() => document.fonts.ready);
await page.waitForTimeout(300);
if (actions) {
  const mod = await import(path.resolve(actions));
  await mod.default(page);
}
const rects = await page.evaluate(() => [...document.querySelectorAll('[id]')].filter(e => !(e instanceof SVGElement)).map(e => { const b = e.getBoundingClientRect(); return `RECT ${e.id} ${+b.x.toFixed(3)} ${+b.y.toFixed(3)} ${+b.width.toFixed(3)} ${+b.height.toFixed(3)}`; }));
for (const l of rects) console.log(l);
if (out) await page.screenshot({ path: out });
await browser.close();
