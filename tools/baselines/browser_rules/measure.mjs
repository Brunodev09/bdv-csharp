// Makes chrome.json: the place of every element with a data-k within its section, and the scroll and inner size of every
// element with a data-s, in Chrome at normal scale.
//   node measure.mjs <folder with node_modules/playwright-core>
import { readFileSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const { chromium } = createRequire(process.argv[2] + '/package.json')('playwright-core');
const fontAddress = name => 'data:font/woff2;base64,' + readFileSync(`${here}/${name}`).toString('base64');
const page = readFileSync(here + '/page.html', 'utf8').replace(/FONTS\/([\w-]+\.woff2)/g, (_, name) => fontAddress(name));
const browser = await chromium.launch({ channel: 'chrome', headless: true });
const tab = await browser.newPage({ viewport: { width: 1200, height: 3000 }, deviceScaleFactor: 1 });
await tab.setContent('<!doctype html><body style="margin:0">' + page);
await tab.evaluate(() => Promise.all(['400', '600'].map(weight => document.fonts.load(weight + ' 16px RulesInter'))));
const places = await tab.evaluate(() => Object.fromEntries([...document.querySelectorAll('[data-k]')].map(element => {
  const section = element.closest('section').getBoundingClientRect();
  const place = element.getBoundingClientRect();
  const numbers = [place.x - section.x, place.y - section.y, place.width, place.height];
  return [element.dataset.k, numbers.map(number => Math.round(number * 1000) / 1000)];
})));
Object.assign(places, await tab.evaluate(() => Object.fromEntries([...document.querySelectorAll('[data-s]')].map(element =>
  [element.dataset.s, [element.scrollWidth, element.scrollHeight, element.clientWidth, element.clientHeight]]))));
await browser.close();
writeFileSync(here + '/chrome.json', JSON.stringify(places).replaceAll('],', '],\n') + '\n');
console.log(Object.keys(places).length + ' places');
