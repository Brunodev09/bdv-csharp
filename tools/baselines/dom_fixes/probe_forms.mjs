// Chrome half of the dom-fixes forms gate: forms.html + forms_scenarios.json with real input (Playwright mouse / keyboard)
// and the API steps; prints one line per logged event ("== scenario" headers), the same lines tools/check_dom_fixes.cs logs.
//   node tools/baselines/dom_fixes/probe_forms.mjs > tools/baselines/dom_fixes/forms.out
import { createRequire } from 'module';
import fs from 'fs'; import path from 'path';
const PW = process.env.PW_DIR ?? '/Users/brunogiannotti/Desktop/Work/bdv-architect/mothlight/';
const { chromium } = createRequire(PW)('playwright-core');
const dir = path.dirname(new URL(import.meta.url).pathname);
const html = fs.readFileSync(path.join(dir, 'forms.html'), 'utf8');
const scenarios = JSON.parse(fs.readFileSync(path.join(dir, 'forms_scenarios.json'), 'utf8'));
const browser = await chromium.launch({ channel: 'chrome', headless: true });
const page = await browser.newPage({ viewport: { width: 800, height: 900 }, deviceScaleFactor: 1 });
page.on('pageerror', e => console.error('[pageerror]', e.message));
await page.setContent(html, { waitUntil: 'load' });
await page.evaluate(fs.readFileSync(path.join(dir, 'forms_logger.js'), 'utf8'));
for (const [name, steps] of scenarios) {
  console.log('== ' + name);
  for (const st of steps) {
    const [op, a, b, c] = st;
    if (op === 'click') { const r = await page.evaluate(s => { const b = document.querySelector(s).getBoundingClientRect(); return [b.x + b.width / 2, b.y + b.height / 2]; }, a); await page.mouse.click(r[0], r[1]); }
    else if (op === 'press') await page.keyboard.press(a === ' ' ? 'Space' : a);
    else if (op === 'type') await page.keyboard.type(a);
    else if (op === 'focus') await page.evaluate(s => document.querySelector(s).focus(), a);
    else if (op === 'state') await page.evaluate(s => window.__state(s), a);
    else if (op === 'api') await page.evaluate(([a, b, c]) => window.__api(a, b, c), [a, b ?? null, c ?? null]);
    else throw new Error('unknown step ' + op);
    await page.waitForTimeout(30);
  }
  const lines = await page.evaluate(() => { const l = window.__log; window.__log = []; return l; });
  for (const l of lines) console.log(l);
  await page.evaluate(() => { document.activeElement?.blur(); window.__log = []; });
}
await browser.close();
