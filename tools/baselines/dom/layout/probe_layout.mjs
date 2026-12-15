// Chrome half of the layout parity loop (tables, floats, sticky, …): renders each page with setContent and writes
// <page>.rects (getBoundingClientRect of every id'd element) and <page>.png next to it (or into --out).
//   node tools/baselines/dom/layout/probe_layout.mjs [--size=800x600] [--out=dir] [--norects] [--nopng] page1.html page2.html …
// playwright-core comes from the MOTHLIGHT folder (PW_DIR overrides); one Chrome for all pages, the TS team's shot lock.
import { createRequire } from 'module';
import fs from 'fs'; import path from 'path';
const PW = process.env.PW_DIR ?? '/Users/brunogiannotti/Desktop/Work/bdv-architect/mothlight/';
const { chromium } = createRequire(PW)('playwright-core');
const args = process.argv.slice(2);
const opt = Object.fromEntries(args.filter(a => a.startsWith('--')).map(a => { const i = a.indexOf('='); return i < 0 ? [a.slice(2), 'true'] : [a.slice(2, i), a.slice(i + 1)]; }));
const pages = args.filter(a => !a.startsWith('--'));
const lock = path.join(PW, '.shotlock');
for (const t0 = Date.now(); ;) { try { fs.mkdirSync(lock); break; } catch { if (Date.now() - fs.statSync(lock).mtimeMs > 90000) try { fs.rmdirSync(lock); } catch {} if (Date.now() - t0 > 480000) throw new Error('shot lock'); await new Promise(r => setTimeout(r, 400)); } }
process.on('exit', () => { try { fs.rmdirSync(lock); } catch {} });
// --scrollbars: show them as a desktop Chrome with styled ::-webkit-scrollbar does (MOTHLIGHT pages: every scroller is
// styled, so it keeps its gutter); otherwise hidden — unstyled ones are overlay scrollbars on macOS, as in the engine
// (headless Chrome would draw classic 15 px ones)
const browser = await chromium.launch({ channel: 'chrome', headless: true, ...(opt.scrollbars ? { ignoreDefaultArgs: ['--hide-scrollbars'] } : {}) });
try {
  for (const file of pages) {
    const html = fs.readFileSync(file, 'utf8');
    const m = /<!--\s*size\s+(\d+)x(\d+)\s*-->/.exec(html);
    const [w, h] = m ? [+m[1], +m[2]] : (opt.size || '800x600').split('x').map(Number);
    const page = await browser.newPage({ viewport: { width: w, height: h }, deviceScaleFactor: 1 });
    page.on('pageerror', e => console.error('[pageerror]', e.message));
    await page.route(/fonts\.(googleapis|gstatic)\.com/, r => r.abort());
    await page.setContent(html, { waitUntil: 'load' });
    await page.evaluate(() => document.fonts.ready);
    await page.waitForTimeout(150);
    // optional scripted state (scroll positions for sticky tests): <script id="probe-setup"> … </script> runs before measuring
    await page.evaluate(() => { for (const e of document.querySelectorAll('[data-scrolltop], [data-scrollleft]')) { if (e.dataset.scrolltop) e.scrollTop = +e.dataset.scrolltop; if (e.dataset.scrollleft) e.scrollLeft = +e.dataset.scrollleft; } });
    await page.waitForTimeout(50);
    const within = opt.within ?? (/<!--\s*within\s+(\S+)\s*-->/.exec(html)?.[1]);
    const rects = await page.evaluate(sel => { const root = sel ? document.querySelector(sel) : null; return (root ? [root, ...root.querySelectorAll('[id]')] : [...document.querySelectorAll('[id]')]).filter(e => e.id && e.id !== 'probe-setup').map(e => { const b = e.getBoundingClientRect(); return `RECT ${e.id} ${+b.x.toFixed(3)} ${+b.y.toFixed(3)} ${+b.width.toFixed(3)} ${+b.height.toFixed(3)}`; }); }, within);
    const base = path.join(opt.out ?? path.dirname(file), path.basename(file, '.html'));
    if (opt.norects !== 'true') fs.writeFileSync(base + '.rects', rects.join('\n') + '\n');
    if (opt.print === 'true') console.log(rects.join('\n'));
    // <!-- hits x,y x,y … -->: document.elementFromPoint at each point (id, or tag) → <page>.hits
    const hm = /<!--\s*hits\s+([\d,.\s]+?)\s*-->/.exec(html);
    if (hm) {
      const pts = hm[1].trim().split(/\s+/).map(p => p.split(',').map(Number));
      const hits = await page.evaluate(pts => pts.map(([x, y]) => { const e = document.elementFromPoint(x, y); return `HIT ${x} ${y} ${e ? (e.id || e.localName) : 'null'}`; }), pts);
      if (opt.norects !== 'true') fs.writeFileSync(base + '.hits', hits.join('\n') + '\n');
      if (opt.print === 'true') console.log(hits.join('\n'));
    }
    if (opt.nopng !== 'true') await page.screenshot({ path: base + '.png' });
    await page.close();
    console.error('probed', file, `${w}x${h}`, rects.length, 'rects');
  }
} finally { await browser.close(); }
