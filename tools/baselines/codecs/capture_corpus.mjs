// Whole-corpus decode statistics from Chrome for tools/check_audio_codecs.cs: every MP3 under MALLEUS's vo/ and every
// Ogg Vorbis file under its tools/sfx/raw/, decoded by decodeAudioData at the file's own rate. Stores per file: length,
// channels, sample rate, per-channel peak and sum of squares (no samples) — the gate decodes the same files natively
// and compares, so every real asset is covered without storing reference audio.
//
//   node tools/baselines/codecs/capture_corpus.mjs [malleusDir]
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
import { fileURLToPath } from 'url';
const here = path.dirname(fileURLToPath(import.meta.url));
const malleus = process.argv[2] || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus';
const require = createRequire(process.env.PLAYWRIGHT_FROM || path.join(malleus, 'package.json'));
const { chromium } = require('playwright-core');

const walk = (d, ext, out = []) => { for (const e of fs.readdirSync(d, { withFileTypes: true })) { const p = path.join(d, e.name); if (e.isDirectory()) walk(p, ext, out); else if (e.name.endsWith(ext)) out.push(p); } return out; };
const files = [...walk(path.join(malleus, 'vo'), '.mp3'), ...walk(path.join(malleus, 'tools/sfx/raw'), '.ogg'), ...walk(path.join(malleus, 'tools/sfx/raw'), '.mp3')].sort();
function nativeRate(b) {
  const v = b.indexOf(Buffer.from('\x01vorbis', 'latin1'));
  if (b.subarray(0, 4).toString('latin1') === 'OggS' && v >= 0) return b.readUInt32LE(v + 12);
  let p = 0;
  if (b.subarray(0, 3).toString('latin1') === 'ID3') p = 10 + ((b[6] << 21) | (b[7] << 14) | (b[8] << 7) | b[9]);
  for (; p + 4 <= b.length; p++) {
    const h = b.readUInt32BE(p);
    if ((h >>> 21) !== 0x7ff) continue;
    const ver = (h >>> 19) & 3, layer = (h >>> 17) & 3, sri = (h >>> 10) & 3;
    if (layer !== 1 || sri === 3 || ver === 1) continue;
    return { 3: [44100, 48000, 32000], 2: [22050, 24000, 16000], 0: [11025, 12000, 8000] }[ver][sri];
  }
  return 0;
}
const browser = await chromium.launch({ channel: 'chrome', headless: true });
const page = await browser.newPage();
await page.goto('about:blank');
const out = { chrome: browser.version(), root: malleus, files: {} };
let n = 0, ms = 0;
for (const f of files) {
  const b = fs.readFileSync(f), rate = nativeRate(b);
  const r = await page.evaluate(async ([b64, rate]) => {
    const bin = atob(b64), u8 = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) u8[i] = bin.charCodeAt(i);
    const t0 = performance.now();
    try {
      const buf = await new OfflineAudioContext(1, 1, rate).decodeAudioData(u8.buffer);
      const ms = performance.now() - t0, peak = [], sumSq = [];
      for (let c = 0; c < buf.numberOfChannels; c++) { const d = buf.getChannelData(c); let p = 0, s = 0; for (let i = 0; i < d.length; i++) { const v = d[i]; if (v > p) p = v; else if (-v > p) p = -v; s += v * v; } peak.push(p); sumSq.push(s); }
      return { length: buf.length, channels: buf.numberOfChannels, sampleRate: buf.sampleRate, peak, sumSq, ms };
    } catch (e) { return { error: String(e) }; }
  }, [b.toString('base64'), rate]);
  out.files[path.relative(malleus, f)] = r;
  if (!r.error) ms += r.ms;
  if (++n % 500 === 0) console.log(n, '/', files.length);
}
fs.writeFileSync(path.join(here, 'chrome_corpus.json'), JSON.stringify(out));
console.log(`${n} files, Chrome decode time ${ms.toFixed(0)} ms total`);
await browser.close();
