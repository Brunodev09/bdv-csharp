// Chrome reference for the Delvehold UI chunk (HUD top-left + Menu window + confirm) built by the REAL TS code
// (served by Delvehold's Vite dev server at :5205) on a blank page. Web fonts are blocked and Cinzel / Lora are mapped
// to installed faces with @font-face local() so Chrome and the C# port use the same fonts.
// usage: node ts_delvehold.mjs <out.png> <out.json> [WxH] [scene]
import { createRequire } from 'module';
const require = createRequire('/Users/brunogiannotti/dev/bdv-eng3/threejs-ref/');
const { chromium } = require('playwright-core');
import fs from 'fs';
const [,, outPng, outJson, wh, scene = 'menu'] = process.argv;
const [w, h] = (wh || '1600x900').split('x').map(Number);

export const FONTS = `
@font-face{font-family:Cinzel;font-weight:100 500;src:local("Copperplate")}
@font-face{font-family:Cinzel;font-weight:600 1000;src:local("Copperplate-Bold")}
@font-face{font-family:Lora;font-style:normal;font-weight:100 500;src:local("Georgia")}
@font-face{font-family:Lora;font-style:normal;font-weight:600 1000;src:local("Georgia-Bold")}
@font-face{font-family:Lora;font-style:italic;font-weight:100 500;src:local("Georgia-Italic")}
@font-face{font-family:Lora;font-style:italic;font-weight:600 1000;src:local("Georgia-BoldItalic")}
`;

const html = `<!doctype html><html><head><meta charset="utf-8"><style>html,body{margin:0;height:100%;background:#5c5040}</style></head>
<body><script type="module" src="/__domtest.js"></script></body></html>`;

const js = `
import { createMockApi } from '/src/ui/mock.ts';
import { BASE_CSS } from '/src/ui/styles.ts';
import { HUD_CSS, TopLeft } from '/src/ui/hud.ts';
import { COMMON_CSS } from '/src/ui/windows/common.ts';
import { MISC_CSS, MenuWin } from '/src/ui/windows/misc.ts';
import { ornamentVars, iconURL } from '/src/ui/gfx.ts';
import { d, btn, safe } from '/src/ui/dom.ts';
const FONTS = ${JSON.stringify(FONTS)};
const st = document.createElement('style'); st.id = 'dh-ui-css';
st.textContent = FONTS + ornamentVars() + '\\n' + [BASE_CSS, HUD_CSS, COMMON_CSS, MISC_CSS].join('\\n');
document.head.appendChild(st);
const api = createMockApi({ panel: 'hud' });
const hv = api.hud();
const ctx = { api, tip: { attach() {} }, hud: hv, state: {}, scale: () => 1, summaries: [], selected: [], primary: null,
  open() {}, close() {}, toggle() {}, isOpen: () => false, confirm() {}, toast() {}, dirty() {}, setting: (k, v) => v, startBuild() {}, cancelModes() {} };
const rootEl = d('dh-root'); const worldEl = d('dh-world'); const ui = d('dh-ui');
rootEl.append(worldEl, ui); document.body.appendChild(rootEl);
const hudL = d(null); hudL.style.cssText = 'position:absolute;inset:0;pointer-events:none';
const winL = d(null); winL.style.cssText = 'position:absolute;inset:0;pointer-events:none';
const topL = d(null); topL.style.cssText = 'position:absolute;inset:0;pointer-events:none';
ui.append(hudL, winL, topL);
for (const l of [hudL, winL, topL]) l.classList.add('pe-none');
const tl = new TopLeft(ctx);
tl.update(hv);
hudL.append(tl.el, tl.list);
for (const e of [tl.el, tl.list]) e.style.pointerEvents = 'auto';
const scene = ${JSON.stringify(scene)};
if (scene === 'menu' || scene === 'confirm') { const menu = new MenuWin(ctx); winL.appendChild(menu.el); menu.open(); }
if (scene === 'confirm') {
  const text = 'Quit to the title screen? Unsaved progress will be lost.', okLabel = 'Quit';
  const bg = d('dh-modal-bg'); bg.style.pointerEvents = 'auto'; bg.style.background = 'rgba(8,7,10,.62)';
  const done = () => { wrap.remove(); };
  const box = d('dh-win dh-panel dh-confirm', d('cf-body', text), d('cf-btns', btn('Cancel', '', done), btn(okLabel, 'red', () => { done(); })));
  box.style.pointerEvents = 'auto';
  const wrap = d(null, bg, box); wrap.style.cssText = 'position:absolute;inset:0;pointer-events:none';
  topL.appendChild(wrap);
}
// the UI scale (index.ts applyScale)
const userScale = 1;
const s = Math.max(0.5, Math.min(1.6, Math.min(innerWidth / 1920, innerHeight / 1080) * userScale));
const scale = Math.round(s * 1000) / 1000;
ui.style.width = innerWidth / scale + 'px';
ui.style.height = innerHeight / scale + 'px';
ui.style.transform = 'scale(' + scale + ')';
// icons the chunk uses (the C# port loads exactly these PNGs)
const icons = {};
for (const id of ['btn_guild', 'renown', 'gold', 'members', 'day', 'night', 'clock', 'pause', 'play', 'fast', 'faster', ...hv.regionEffects.map(e => e.icon)]) icons['ui/' + id] = iconURL('ui', id);
for (const r of hv.resources) icons['item/' + r.id] = iconURL('item', r.id);
window.__out = { hv, icons, fontsCss: FONTS, css: { BASE_CSS, HUD_CSS, COMMON_CSS, MISC_CSS }, ornamentVars: ornamentVars() };
window.__probe = () => {
  const out = [];
  let i = 0;
  for (const e of rootEl.querySelectorAll('*')) {
    const r = e.getBoundingClientRect();
    out.push({ i: i++, tag: e.tagName.toLowerCase(), cls: e.className || '', x: r.x, y: r.y, w: r.width, h: r.height });
  }
  return out;
};
window.__ready = true;
`;

const browser = await chromium.launch({ channel: 'chrome', headless: true });
const page = await browser.newPage({ viewport: { width: w, height: h }, deviceScaleFactor: 1 });
page.on('console', m => console.error('[console]', m.text()));
page.on('pageerror', e => console.error('[pageerror]', e.message));
await page.route(/fonts\.(googleapis|gstatic)\.com/, r => r.abort());
await page.route('http://localhost:5205/__domtest.html', r => r.fulfill({ body: html, contentType: 'text/html' }));
await page.route('http://localhost:5205/__domtest.js', r => r.fulfill({ body: js, contentType: 'application/javascript' }));
await page.goto('http://localhost:5205/__domtest.html');
await page.waitForFunction(() => window.__ready === true, null, { timeout: 60000 });
await page.evaluate(() => document.fonts.ready);
await page.waitForTimeout(300);
const out = await page.evaluate(() => ({ ...window.__out, rects: window.__probe() }));
if (outJson) fs.writeFileSync(outJson, JSON.stringify(out, null, 1));
if (outPng) await page.screenshot({ path: outPng });
console.log('rects', out.rects.length, 'icons', Object.keys(out.icons).length);
await browser.close();
