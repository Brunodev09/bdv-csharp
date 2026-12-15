#!/usr/bin/env node
// Pixel comparison of two screenshots (e.g. Chrome reference vs BdvEngine), no npm deps.
//
//   node compare.mjs a.png b.png [--out diff.png] [--crop x,y,w,h] [--gain 4] [--down 2] [--heat-only] [--max-mean 1.5]
//
// Prints one JSON line:
//   { meanAbs, max, pctOver16, over24, size, ... }
//   meanAbs   mean |Δ| over all pixels and the R,G,B channels, 0..255 (same formula as tools/check_dom.cs `Diff`)
//   max       largest single-channel |Δ|
//   pctOver16 % of pixels whose largest channel |Δ| is > 16
//   over24    number of pixels whose largest channel |Δ| is > 24 (check_dom's "px > 24")
//   size      [w, h] compared (after --crop); sizeMismatch is set when the inputs differ (the overlap is compared)
// Alpha is ignored (RGB compared as stored); translucentPx counts pixels with alpha < 255 in either image, as a hint
// that an engine capture kept a framebuffer alpha that Chrome's opaque screenshots never have.
// --out writes a side-by-side PNG: [ A | B | heatmap ]; the heatmap is A's luminance dimmed to 30 % with the per-pixel
//       max-channel |Δ| × gain painted over it (dark blue → magenta → orange → white). --heat-only writes just the heatmap,
//       --down N box-downsamples the output by N (e.g. 2 for a 2400×450 strip from two 1600×900 shots).
// --max-mean X exits with code 1 when meanAbs > X (for scripts / gates).
import { readPng } from './png.mjs';
import { compareImages, writeDiffImage } from './imgdiff.mjs';

const args = process.argv.slice(2);
const pos = [], opt = {};
for (let i = 0; i < args.length; i++) {
  const a = args[i];
  if (a.startsWith('--')) {
    const eq = a.indexOf('=');
    if (eq > 0) opt[a.slice(2, eq)] = a.slice(eq + 1);
    else if (['heat-only', 'quiet'].includes(a.slice(2))) opt[a.slice(2)] = true;
    else opt[a.slice(2)] = args[++i];
  } else pos.push(a);
}
if (pos.length < 2) {
  console.error('usage: node compare.mjs a.png b.png [--out diff.png] [--crop x,y,w,h] [--gain 4] [--down 2] [--heat-only] [--max-mean X]');
  process.exit(2);
}

const A = readPng(pos[0]), B = readPng(pos[1]);
const crop = opt.crop ? opt.crop.split(',').map(Number) : null;
const r = compareImages(A, B, crop);
if (opt.out) writeDiffImage(opt.out, A, B, r, +(opt.gain ?? 4), !!opt['heat-only'], +(opt.down ?? 1));
const { _diff, _rect, ...json } = r;
if (opt.out) json.out = opt.out;
console.log(JSON.stringify(json));
if (opt['max-mean'] !== undefined && r.meanAbs > +opt['max-mean']) process.exit(1);
