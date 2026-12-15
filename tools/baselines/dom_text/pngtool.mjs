// Tiny PNG tool for the dom-text parity loop (no packages): diff two screenshots and write a side-by-side sheet.
//   node pngtool.mjs diff a.png b.png [sheet.png] [--crop=x,y,w,h] [--zoom=N] [--tol=24]
// prints: mean |Δ| (per channel, 0–255 like check_dom's Diff), max, pixels off by > tol; the sheet is A | B | |A−B|×4.
import fs from 'fs';
import zlib from 'zlib';

export function readPng(file) {
  const b = fs.readFileSync(file);
  let p = 8, w = 0, h = 0, ct = 0, bd = 0; const idat = [];
  while (p < b.length) {
    const len = b.readUInt32BE(p), type = b.toString('ascii', p + 4, p + 8), d = b.subarray(p + 8, p + 8 + len);
    if (type === 'IHDR') { w = d.readUInt32BE(0); h = d.readUInt32BE(4); bd = d[8]; ct = d[9]; }
    else if (type === 'IDAT') idat.push(d);
    else if (type === 'IEND') break;
    p += 12 + len;
  }
  if (bd !== 8) throw new Error('only 8-bit PNGs');
  const ch = ct === 6 ? 4 : ct === 2 ? 3 : ct === 0 ? 1 : ct === 4 ? 2 : 0;
  const raw = zlib.inflateSync(Buffer.concat(idat));
  const stride = w * ch, out = Buffer.alloc(w * h * 4), prev = Buffer.alloc(stride), cur = Buffer.alloc(stride);
  for (let y = 0; y < h; y++) {
    const f = raw[y * (stride + 1)]; const src = raw.subarray(y * (stride + 1) + 1, (y + 1) * (stride + 1));
    for (let i = 0; i < stride; i++) {
      const a = i >= ch ? cur[i - ch] : 0, up = prev[i], c = i >= ch ? prev[i - ch] : 0;
      let v = src[i];
      if (f === 1) v += a; else if (f === 2) v += up; else if (f === 3) v += (a + up) >> 1;
      else if (f === 4) { const pp = a + up - c, pa = Math.abs(pp - a), pb = Math.abs(pp - up), pc = Math.abs(pp - c); v += pa <= pb && pa <= pc ? a : pb <= pc ? up : c; }
      cur[i] = v & 255;
    }
    for (let x = 0; x < w; x++) {
      const o = (y * w + x) * 4, s = x * ch;
      if (ch >= 3) { out[o] = cur[s]; out[o + 1] = cur[s + 1]; out[o + 2] = cur[s + 2]; out[o + 3] = ch === 4 ? cur[s + 3] : 255; }
      else { out[o] = out[o + 1] = out[o + 2] = cur[s]; out[o + 3] = ch === 2 ? cur[s + 1] : 255; }
    }
    cur.copy(prev);
  }
  return { w, h, data: out };
}

const crcTable = new Int32Array(256).map((_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; return c; });
function crc(buf) { let c = -1; for (const x of buf) c = crcTable[(c ^ x) & 255] ^ (c >>> 8); return (c ^ -1) >>> 0; }
export function writePng(file, img) {
  const { w, h, data } = img;
  const raw = Buffer.alloc((w * 4 + 1) * h);
  for (let y = 0; y < h; y++) { raw[y * (w * 4 + 1)] = 0; data.copy(raw, y * (w * 4 + 1) + 1, y * w * 4, (y + 1) * w * 4); }
  const chunk = (t, d) => { const l = Buffer.alloc(4); l.writeUInt32BE(d.length); const td = Buffer.concat([Buffer.from(t, 'ascii'), d]); const c = Buffer.alloc(4); c.writeUInt32BE(crc(td)); return Buffer.concat([l, td, c]); };
  const ihdr = Buffer.alloc(13); ihdr.writeUInt32BE(w, 0); ihdr.writeUInt32BE(h, 4); ihdr[8] = 8; ihdr[9] = 6;
  fs.writeFileSync(file, Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk('IHDR', ihdr), chunk('IDAT', zlib.deflateSync(raw)), chunk('IEND', Buffer.alloc(0))]));
}

export function diff(a, b, crop, tol = 24) {
  const [x0, y0, cw, chh] = crop || [0, 0, Math.min(a.w, b.w), Math.min(a.h, b.h)];
  let sum = 0, max = 0, over = 0;
  for (let y = y0; y < y0 + chh; y++) for (let x = x0; x < x0 + cw; x++) {
    const i = (y * a.w + x) * 4, j = (y * b.w + x) * 4;
    let m = 0;
    for (let c = 0; c < 3; c++) { const d = Math.abs(a.data[i + c] - b.data[j + c]); sum += d; if (d > m) m = d; }
    if (m > max) max = m; if (m > tol) over++;
  }
  return { mean: sum / (3 * cw * chh), max, over };
}

export function sheet(a, b, crop, zoom = 1) {
  const [x0, y0, cw, chh] = crop || [0, 0, Math.min(a.w, b.w), Math.min(a.h, b.h)];
  const W = cw * zoom, H = chh * zoom, gap = 6, out = { w: W * 3 + gap * 2, h: H, data: Buffer.alloc((W * 3 + gap * 2) * H * 4, 255) };
  for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
    const sx = x0 + Math.floor(x / zoom), sy = y0 + Math.floor(y / zoom);
    const i = (sy * a.w + sx) * 4, j = (sy * b.w + sx) * 4;
    for (let c = 0; c < 4; c++) {
      out.data[(y * out.w + x) * 4 + c] = a.data[i + c];
      out.data[(y * out.w + x + W + gap) * 4 + c] = b.data[j + c];
      out.data[(y * out.w + x + 2 * (W + gap)) * 4 + c] = c === 3 ? 255 : Math.min(255, Math.abs(a.data[i + c] - b.data[j + c]) * 4);
    }
  }
  return out;
}

if (process.argv[1] && process.argv[1].endsWith('pngtool.mjs')) {
  const args = process.argv.slice(2);
  const opt = Object.fromEntries(args.filter(a => a.startsWith('--')).map(a => a.slice(2).split('=')));
  const pos = args.filter(a => !a.startsWith('--'));
  if (pos[0] === 'diff') {
    const a = readPng(pos[1]), b = readPng(pos[2]);
    const crop = opt.crop ? opt.crop.split(',').map(Number) : null;
    const r = diff(a, b, crop, +(opt.tol || 24));
    console.log(`mean |d| ${r.mean.toFixed(3)}  max ${r.max}  >${opt.tol || 24}: ${r.over} px` + (a.w !== b.w || a.h !== b.h ? `  (SIZE ${a.w}x${a.h} vs ${b.w}x${b.h})` : ''));
    if (pos[3]) writePng(pos[3], sheet(a, b, crop, +(opt.zoom || 1)));
  }
}
// node pngtool.mjs px a.png x,y [x,y …]  → the RGBA at each point; col a.png x y0 y1 → a column of pixels
if (process.argv[1] && process.argv[1].endsWith('pngtool.mjs') && process.argv[2] === 'px') {
  const a = readPng(process.argv[3]);
  for (const p of process.argv.slice(4)) { const [x, y] = p.split(',').map(Number); const i = (y * a.w + x) * 4; console.log(`${x},${y}: ${a.data[i]},${a.data[i + 1]},${a.data[i + 2]},${a.data[i + 3]}`); }
}
if (process.argv[1] && process.argv[1].endsWith('pngtool.mjs') && (process.argv[2] === 'col' || process.argv[2] === 'row')) {
  const a = readPng(process.argv[3]); const [k, s, e] = process.argv.slice(4).map(Number); const out = [];
  for (let t = s; t <= e; t++) { const [x, y] = process.argv[2] === 'col' ? [k, t] : [t, k]; const i = (y * a.w + x) * 4; out.push(`${t}:${a.data[i]},${a.data[i + 1]},${a.data[i + 2]}`); }
  console.log(out.join(' '));
}
