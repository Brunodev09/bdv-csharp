// Static snapshot of a MOTHLIGHT desktop (TS dev server http://localhost:5270) with its fx SVG filter defs — the real content of
// the dom-filter gate. Opens Veil + Murmur + Notes and writes ml_plain.html (scripts dropped, animations off, @fontsource url()s
// pointed at the C# project's copies) and ml_tear5.txt (fx/svg.ts tearPool[5]). The gate applies the fx at fixed parameters on
// both sides (fx_actions.mjs in Chrome, sketches/dom_filter.cs --fx in the engine): crt, desk or both.
//   node tools/baselines/dom_filter/snap_desk.mjs [outdir]
import { createRequire } from 'module';
import fs from 'fs';
const require = createRequire('/Users/brunogiannotti/Desktop/Work/bdv-architect/mothlight/');
const { chromium } = require('playwright-core');
const outDir = process.argv[2] || 'sketches/assets/dom/filter';
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--mute-audio'] });
const page = await browser.newPage({ viewport: { width: 1600, height: 900 } });
await page.routeWebSocket(/./, () => {});
await page.goto('http://localhost:5270/?quick=1&nosave=1&seed=7&rand=1', { waitUntil: 'load', timeout: 60000 });
try { await page.waitForFunction(() => window.__ready === true, null, { timeout: 60000 }); } catch {}
await page.evaluate(() => { window.dbg.open('veil'); window.dbg.open('murmur'); window.dbg.open('notes'); });
await page.waitForTimeout(1500);
const tear = await page.evaluate(async () => {
  const svg = await import('/src/content/fx/svg.ts');
  svg.ensureDefs();
  return svg.tearPool[5];
});
let base = await page.evaluate(() => {
  for (const s of document.querySelectorAll('script')) s.remove();
  return '<!doctype html>\n' + document.documentElement.outerHTML;
});
base = base.replace(/url\((['"]?)\/node_modules\/@fontsource\/([a-z0-9-]+)\/files\/([^'")]+)\1\)/g, (m, q, fam, file) => `url(${q}/src/Examples/Mothlight/assets/fonts/${fam}/files/${file}${q})`);
base = base.replace('<head>', '<head><meta charset="utf-8"><style>*, *::before, *::after { animation: none !important; transition: none !important; caret-color: transparent !important; }</style>');
fs.writeFileSync(`${outDir}/ml_plain.html`, base);
fs.writeFileSync(`${outDir}/ml_tear5.txt`, tear);
console.log('saved', outDir + '/ml_plain.html', base.length, 'bytes (+ ml_tear5.txt, the tear map the gate sets)');
await browser.close();
