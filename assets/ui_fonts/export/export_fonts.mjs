// Chrome glyph-atlas export for web fonts the engine has no file for (Netherreign's port_ui_fonts.mjs procedure, standalone),
// loaded by WebFonts.cs from assets/ui_fonts/. The fonts only exist in the browser: each game's own dev server serves
// <game>/shots/tsnet/font_export.html = the <link> tags of the game's index.html (Google Fonts) + font_export_body.html;
// Chrome lays each face out as DOM text and this script screenshots the atlases →
// <out>/<id>_<size>.png + <out>/<id>.json (Fonts.LoadAtlas's multi-size coverage format). Re-encode the PNGs with
// PIL optimize=True afterwards (lossless, ~20 % smaller). Delete the temporary font_export.html pages when done.
//   node assets/ui_fonts/export/export_fonts.mjs assets/ui_fonts [id ...]
const { chromium } = await import('/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules/playwright-core/index.mjs');
import { mkdirSync, writeFileSync } from 'fs';
import { join } from 'path';
const CL = 'http://localhost:5225/shots/tsnet/font_export.html', DD = 'http://localhost:5230/shots/tsnet/font_export.html';
const BIG = '86,100,120,144';
// MALLEUS (port 5240): its index.html <link> tags + font_export_body.html in a page of your own (FONT_PAGE_ML=file:///…),
// so nothing is written into the game folder
const ML = process.env.FONT_PAGE_ML ?? 'http://localhost:5240/shots/tsnet/font_export.html';
const FACES = {
  grenze_gotisch_400: [CL, 'Grenze Gotisch', 400, 0, BIG], grenze_gotisch_600: [CL, 'Grenze Gotisch', 600, 0, BIG], grenze_gotisch_800: [CL, 'Grenze Gotisch', 800, 0, BIG],
  pirata_one_400: [CL, 'Pirata One', 400, 0, BIG],
  cinzel_decorative_400: [CL, 'Cinzel Decorative', 400, 0, BIG], cinzel_decorative_700: [CL, 'Cinzel Decorative', 700, 0, BIG], cinzel_decorative_900: [CL, 'Cinzel Decorative', 900, 0, BIG],
  cinzel_400: [CL, 'Cinzel', 400, 0, BIG], cinzel_800: [CL, 'Cinzel', 800, 0, BIG],
  alegreya_600: [CL, 'Alegreya', 600, 0, ''], alegreya_sc_400: [CL, 'Alegreya SC', 400, 0, ''],
  im_fell_english_400: [CL, 'IM Fell English', 400, 0, ''], im_fell_english_400i: [CL, 'IM Fell English', 400, 1, ''], im_fell_english_sc_400: [CL, 'IM Fell English SC', 400, 0, ''],
  fredoka_400: [CL, 'Fredoka', 400, 0, ''], fredoka_600: [CL, 'Fredoka', 600, 0, ''],
  patrick_hand_400: [CL, 'Patrick Hand', 400, 0, ''], caveat_500: [CL, 'Caveat', 500, 0, ''], caveat_700: [CL, 'Caveat', 700, 0, ''],
  special_elite_400: [DD, 'Special Elite', 400, 0, ''],
  unifrakturmaguntia_400: [ML, 'UnifrakturMaguntia', 400, 0, BIG], uncial_antiqua_400: [ML, 'Uncial Antiqua', 400, 0, BIG],
};
const out = process.argv[2];
if (!out) { console.error('usage: node export_fonts.mjs <outDir> [id ...]'); process.exit(2); }
const ids = process.argv.length > 3 ? process.argv.slice(3) : Object.keys(FACES);
mkdirSync(out, { recursive: true });
const browser = await chromium.launch({ channel: 'chrome', headless: true });
try {
  for (const id of ids) {
    const [url, family, weight, italic, big] = FACES[id];
    const t0 = Date.now();
    const page = await browser.newPage({ viewport: { width: 1100, height: 800 }, deviceScaleFactor: 1 });
    await page.routeWebSocket(/./, () => {});
    const errs = [];
    page.on('pageerror', e => errs.push(e.message));
    await page.goto(`${url}?id=${id}&family=${encodeURIComponent(family)}&weight=${weight}&italic=${italic}${big ? '&big=' + big : ''}`, { waitUntil: 'load' });
    await page.waitForFunction(() => window.__ready === true, null, { timeout: 300000, polling: 250 });
    const man = await page.evaluate(() => window.__uiFonts);
    if (!man || man.error) { console.error(id, 'no manifest', man?.error, errs); await page.close(); continue; }
    const atlases = [];
    for (const a of man.atlases) {
      const buf = await page.screenshot({ clip: { x: 0, y: a.y, width: a.w, height: a.h }, omitBackground: true, fullPage: true });
      const file = `${id}_${a.size}.png`;
      writeFileSync(join(out, file), buf);
      atlases.push({ size: a.size, file, w: a.w, h: a.h, glyphs: a.glyphs });
    }
    const json = { face: id, css: man.css, family: man.family, weight: man.weight, italic: man.italic, ascent: man.ascent, descent: man.descent, adv: man.adv, kern: man.kern, atlases };
    writeFileSync(join(out, `${id}.json`), JSON.stringify(json));
    console.log(JSON.stringify({ id, atlases: atlases.length, chars: Object.keys(man.adv).length, kern: Object.keys(man.kern).length, seconds: (Date.now() - t0) / 1000, errors: errs.slice(0, 3) }));
    await page.close();
  }
} finally { await browser.close(); }
