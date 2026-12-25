// Makes scroll.json: what pressing and dragging the scroll bars of scroll.html does in Chrome (scroll_steps.json).
//   node scroll.mjs <folder with node_modules/playwright-core>
import { readFileSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const { chromium } = createRequire(process.argv[2] + '/package.json')('playwright-core');
const steps = JSON.parse(readFileSync(here + '/scroll_steps.json', 'utf8'));
const browser = await chromium.launch({ channel: 'chrome', headless: true, ignoreDefaultArgs: ['--hide-scrollbars'] });
const tab = await browser.newPage({ viewport: { width: 800, height: 600 }, deviceScaleFactor: 1 });
await tab.setContent('<!doctype html>' + readFileSync(here + '/scroll.html', 'utf8'));
await tab.evaluate(() => {
  window.heard = [];
  for (const type of ['pointerdown', 'mousedown', 'pointermove', 'mousemove', 'pointerup', 'mouseup', 'click'])
    addEventListener(type, event => { if (event.buttons || !type.endsWith('move')) heard.push(type + ' ' + (event.target.id || event.target.localName || 'page')); }, true);
});
const answers = {};
for (const { name, box, press, moves } of steps) {
  await tab.evaluate(() => { heard.length = 0; });
  await tab.mouse.move(...press);
  await tab.mouse.down();
  for (const place of moves) await tab.mouse.move(...place);
  await tab.mouse.up();
  await tab.waitForTimeout(700);
  answers[name] = await tab.evaluate(id => ({ left: document.getElementById(id).scrollLeft, top: document.getElementById(id).scrollTop, heard: heard.join(', ') }), box);
}
await browser.close();
writeFileSync(here + '/scroll.json', JSON.stringify(answers, null, 1) + '\n');
console.log(JSON.stringify(answers, null, 1));
