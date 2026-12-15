// Image comparison helpers shared by compare.mjs and chrome_shots.mjs (see compare.mjs for the metric definitions).
import { writePng } from './png.mjs';

export function compareImages(A, B, crop) {
  const W = Math.min(A.width, B.width), H = Math.min(A.height, B.height);
  let [cx, cy, cw, ch] = crop ?? [0, 0, W, H];
  cx = Math.max(0, Math.min(W, cx)); cy = Math.max(0, Math.min(H, cy));
  cw = Math.max(0, Math.min(W - cx, cw)); ch = Math.max(0, Math.min(H - cy, ch));
  const n = cw * ch;
  const diff = new Uint8Array(n);
  let sum = 0, max = 0, over16 = 0, over24 = 0;
  let translucent = 0;
  for (let y = 0; y < ch; y++) {
    for (let x = 0; x < cw; x++) {
      const oa = ((cy + y) * A.width + cx + x) * 4, ob = ((cy + y) * B.width + cx + x) * 4;
      let m = 0;
      for (let c = 0; c < 3; c++) {
        const d = Math.abs(A.data[oa + c] - B.data[ob + c]);
        sum += d; if (d > m) m = d;
      }
      if (A.data[oa + 3] < 255 || B.data[ob + 3] < 255) translucent++;
      diff[y * cw + x] = m;
      if (m > max) max = m;
      if (m > 16) over16++;
      if (m > 24) over24++;
    }
  }
  return {
    meanAbs: n ? +(sum / (3 * n)).toFixed(4) : 0, max, pctOver16: n ? +(100 * over16 / n).toFixed(3) : 0, over24,
    size: [cw, ch], crop: crop ? [cx, cy, cw, ch] : null,
    sizeMismatch: A.width !== B.width || A.height !== B.height ? { a: [A.width, A.height], b: [B.width, B.height] } : undefined,
    translucentPx: translucent || undefined,
    _diff: diff, _rect: [cx, cy, cw, ch],
  };
}

// dark blue → magenta → orange → white
const STOPS = [[0, [20, 20, 90]], [0.25, [170, 30, 170]], [0.55, [255, 120, 30]], [1, [255, 255, 255]]];
function ramp(t) {
  for (let i = 1; i < STOPS.length; i++) {
    if (t <= STOPS[i][0]) {
      const [t0, c0] = STOPS[i - 1], [t1, c1] = STOPS[i], k = (t - t0) / (t1 - t0);
      return [0, 1, 2].map(j => c0[j] + (c1[j] - c0[j]) * k);
    }
  }
  return STOPS[STOPS.length - 1][1];
}

export function writeDiffImage(path, A, B, r, gain, heatOnly, down) {
  const [cx, cy, cw, ch] = r._rect;
  const panels = heatOnly ? 1 : 3, gap = heatOnly ? 0 : 4;
  const OW = cw * panels + gap * (panels - 1), OH = ch;
  const out = new Uint8Array(OW * OH * 4);
  for (let i = 0; i < out.length; i += 4) { out[i] = 60; out[i + 1] = 60; out[i + 2] = 60; out[i + 3] = 255; }
  const put = (px, x, y, rgb) => { const o = (y * OW + px + x) * 4; out[o] = rgb[0]; out[o + 1] = rgb[1]; out[o + 2] = rgb[2]; };
  for (let y = 0; y < ch; y++) {
    for (let x = 0; x < cw; x++) {
      const oa = ((cy + y) * A.width + cx + x) * 4, ob = ((cy + y) * B.width + cx + x) * 4;
      const a = [A.data[oa], A.data[oa + 1], A.data[oa + 2]], b = [B.data[ob], B.data[ob + 1], B.data[ob + 2]];
      const d = r._diff[y * cw + x];
      const lum = (0.2126 * a[0] + 0.7152 * a[1] + 0.0722 * a[2]) * 0.3;
      let h = [lum, lum, lum];
      if (d > 0) {
        const t = Math.min(1, d * gain / 255);
        const c = ramp(t), k = Math.min(1, 0.35 + t * 2);
        h = [0, 1, 2].map(j => lum * (1 - k) + c[j] * k);
      }
      if (heatOnly) put(0, x, y, h);
      else { put(0, x, y, a); put(cw + gap, x, y, b); put(2 * (cw + gap), x, y, h); }
    }
  }
  if (down > 1) {
    const DW = Math.floor(OW / down), DH = Math.floor(OH / down), d2 = new Uint8Array(DW * DH * 4);
    for (let y = 0; y < DH; y++) for (let x = 0; x < DW; x++) {
      for (let c = 0; c < 4; c++) {
        let s = 0;
        for (let j = 0; j < down; j++) for (let i = 0; i < down; i++) s += out[((y * down + j) * OW + x * down + i) * 4 + c];
        d2[(y * DW + x) * 4 + c] = Math.round(s / (down * down));
      }
    }
    writePng(path, DW, DH, d2, 4);
  } else writePng(path, OW, OH, out, 4);
}

