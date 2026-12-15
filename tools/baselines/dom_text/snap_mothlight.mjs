// Static snapshot of a live MOTHLIGHT page (TS dev server http://localhost:5270): the document's HTML with its <style>s, scripts
// dropped, @fontsource url()s pointed at the C# project's copies (src/Examples/Mothlight/assets/fonts) so Chrome (probe_text.mjs,
// served from the repo root) and the engine (sketches/dom_text.cs) load the same files.
//   node tools/baselines/dom_text/snap_mothlight.mjs "<url in the game>" out.html [WxH]
import { createRequire } from 'module';
import fs from 'fs';
const require = createRequire('/Users/brunogiannotti/Desktop/Work/bdv-architect/mothlight/');
const { chromium } = require('playwright-core');
const [,, gameUrl, out, wh] = process.argv;
const [w, h] = (wh || '1600x900').split('x').map(Number);
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--mute-audio'] });
const page = await browser.newPage({ viewport: { width: w, height: h } });
await page.routeWebSocket(/./, () => {});
await page.goto('http://localhost:5270/?quick=1&nosave=1&seed=7&rand=1', { waitUntil: 'load', timeout: 60000 });
try { await page.waitForFunction(() => window.__ready === true, null, { timeout: 60000 }); } catch {}
const dom = await page.evaluate(u => { const s = window.dbg.sites().find(x => u.startsWith(x.id + ':')); return s ? 'http://' + s.domain + u.slice(s.id.length + 1) : u; }, gameUrl);
await page.evaluate(u => window.dbg.nav(u), dom);
try { await page.waitForFunction(() => !document.querySelector('.ml-veil-loading') && document.querySelector('.ml-page'), null, { timeout: 20000 }); } catch {}
await page.waitForTimeout(800);
// freeze animations / timers so the snapshot is one state
let html = await page.evaluate(() => {
  for (const s of document.querySelectorAll('script')) s.remove();
  return '<!doctype html>\n' + document.documentElement.outerHTML;
});
html = html.replace(/url\((['"]?)\/node_modules\/@fontsource\/([a-z0-9-]+)\/files\/([^'")]+)\1\)/g, (m, q, fam, file) => `url(${q}/src/Examples/Mothlight/assets/fonts/${fam}/files/${file}${q})`);
html = html.replace('<head>', '<head><meta charset="utf-8">');
fs.writeFileSync(out, html);
console.log('saved', out, html.length, 'bytes; url', dom);
await browser.close();
