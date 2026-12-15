// Records Chrome's behaviour for tools/check_webapi.cs: runs scenarios.js (IndexedDB, URL, URLSearchParams, atob/btoa,
// TextEncoder/Decoder) and waapi.js (Web Animations sampled through getComputedStyle) in a real page on a real origin
// (IndexedDB needs one) and writes chrome.json next to this file.
//
//   node tools/baselines/webapi/chrome_ref.mjs
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
const require = createRequire('/Users/brunogiannotti/dev/bdv-eng3/threejs-ref/');
const { chromium } = require('playwright-core');
const here = path.dirname(new URL(import.meta.url).pathname);
const scripts = ['scenarios.js', 'waapi.js'].filter(f => fs.existsSync(path.join(here, f))).map(f => fs.readFileSync(path.join(here, f), 'utf8'));
const html = `<!doctype html><html><head><meta charset="utf-8"><style>body{margin:0;font:16px sans-serif}</style></head><body>
<script>${scripts.join('\n;\n')}</script>
<script>
window.__run = async () => {
  const out = {};
  const S = window.__scenarios;
  for (const [name, fn] of Object.entries(S.idb)) { const L = []; try { await fn(L); } catch (e) { L.push('THREW ' + e.name + ': ' + e.message); } out['idb.' + name] = L; }
  for (const name of ['urlCases', 'searchParamsCases', 'encodingCases']) { const L = []; try { S[name](L); } catch (e) { L.push('THREW ' + e.name + ': ' + e.message); } out[name] = L; }
  if (window.__waapi) for (const [name, fn] of Object.entries(window.__waapi)) { const L = []; try { await fn(L); } catch (e) { L.push('THREW ' + e.name + ': ' + e.message); } out['waapi.' + name] = L; }
  return out;
};
</script></body></html>`;
const browser = await chromium.launch({ channel: 'chrome', headless: true });
const page = await browser.newPage({ viewport: { width: 800, height: 600 } });
page.on('console', m => console.error('[console]', m.text()));
page.on('pageerror', e => console.error('[pageerror]', e.message));
await page.route('http://bdv.test/**', r => r.fulfill({ status: 200, contentType: 'text/html', body: html }));
await page.goto('http://bdv.test/', { waitUntil: 'load' });
const out = await page.evaluate(() => window.__run());
fs.writeFileSync(path.join(here, 'chrome.json'), JSON.stringify(out, null, 1));
for (const [k, v] of Object.entries(out)) { console.log('## ' + k); for (const l of v) console.log('  ' + l); }
await browser.close();
