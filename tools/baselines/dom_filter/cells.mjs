// Per-element pixel diff of two screenshots (the dom-filter parity loop): for every "RECT id x y w h" line of a rects file
// (probe_filter.mjs output, CSS px) the rect grown by --pad px, scaled by --dpr: mean |Δ| (per channel, 0–255) and the share
// of pixels off by more than --tol. Prints the worst first; --sheet=out.png writes Chrome | engine | |Δ|×4 for one id (--id).
//   node tools/baselines/dom_filter/cells.mjs chrome.png engine.png rects.txt [--dpr=2] [--pad=14] [--tol=16] [--id=x --sheet=f.png --zoom=2]
import fs from 'fs';
import { readPng, writePng, sheet } from '../dom_text/pngtool.mjs';
const args = process.argv.slice(2);
const opt = Object.fromEntries(args.filter(a => a.startsWith('--')).map(a => a.slice(2).split('=')));
const [ca, cb, rf] = args.filter(a => !a.startsWith('--'));
const A = readPng(ca), B = readPng(cb);
const dpr = +(opt.dpr || 1), pad = +(opt.pad ?? 14), tol = +(opt.tol || 16);
const rows = [];
for (const l of fs.readFileSync(rf, 'utf8').split('\n')) {
  const m = l.match(/^RECT (\S+) ([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+)/);
  if (!m) continue;
  const [x, y, w, h] = [+m[2], +m[3], +m[4], +m[5]];
  const x0 = Math.max(0, Math.floor((x - pad) * dpr)), y0 = Math.max(0, Math.floor((y - pad) * dpr));
  const x1 = Math.min(A.w, Math.ceil((x + w + pad) * dpr)), y1 = Math.min(A.h, Math.ceil((y + h + pad) * dpr));
  let sum = 0, over = 0, n = 0, max = 0;
  for (let yy = y0; yy < y1; yy++) for (let xx = x0; xx < x1; xx++) {
    const i = (yy * A.w + xx) * 4, j = (yy * B.w + xx) * 4;
    let mm = 0;
    for (let c = 0; c < 3; c++) { const d = Math.abs(A.data[i + c] - B.data[j + c]); sum += d; if (d > mm) mm = d; }
    if (mm > tol) over++; if (mm > max) max = mm; n++;
  }
  rows.push({ id: m[1], mean: sum / (3 * n), over: over / n * 100, max, crop: [x0, y0, x1 - x0, y1 - y0] });
  if (opt.id === m[1] && opt.sheet) writePng(opt.sheet, sheet(A, B, [x0, y0, x1 - x0, y1 - y0], +(opt.zoom || 2)));
}
rows.sort((a, b) => b.mean - a.mean);
for (const r of rows) console.log(`CELL ${r.id.padEnd(10)} mean ${r.mean.toFixed(3).padStart(7)}  >${tol}: ${r.over.toFixed(2).padStart(6)}%  max ${r.max}`);
