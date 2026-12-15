// Chrome decodeAudioData references for tools/check_audio_codecs.cs.
//
//   node tools/baselines/codecs/capture.mjs [--only=name,name]
//
// Every file in tools/baselines/codecs/files is decoded by headless Chrome's decodeAudioData:
//   - in an OfflineAudioContext at the file's own sample rate (the raw decoder output: FFmpeg's mp3float / vorbis
//     decoders, no resampling), and
//   - at 48000 and 44100 Hz (what a page's AudioContext gets: Chrome resamples the decoded audio to the context rate).
// Output: tools/baselines/codecs/chrome/<file>@<rate>.f32.gz (channel-planar float32; at most the first MAX_SECONDS of
// each channel at the native rate, 1 s resampled — to keep the baseline small) and chrome/index.json (full length, channels, per-channel peak / sum of
// squares over the whole decode, Chrome version, decode time).
// Needs playwright-core (any game's node_modules: PLAYWRIGHT_FROM=<dir>/package.json).
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
import zlib from 'zlib';
import { fileURLToPath } from 'url';

const here = path.dirname(fileURLToPath(import.meta.url));
const require = createRequire(process.env.PLAYWRIGHT_FROM || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus/package.json');
const { chromium } = require('playwright-core');
const MAX_SECONDS = 2.5, MAX_SECONDS_RESAMPLED = 1.0;

const only = (process.argv.find(a => a.startsWith('--only=')) || '').slice(7).split(',').filter(Boolean);
const filesDir = path.join(here, 'files'), outDir = path.join(here, 'chrome');
fs.mkdirSync(outDir, { recursive: true });
const indexPath = path.join(outDir, 'index.json');
const index = fs.existsSync(indexPath) ? JSON.parse(fs.readFileSync(indexPath, 'utf8')) : {};

// the file's own sample rate (MP3 frame header / Vorbis identification header)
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
const version = browser.version();
const page = await browser.newPage();
await page.goto('about:blank');
for (const file of fs.readdirSync(filesDir).sort()) {
  const name = file;
  if (only.length && !only.some(o => name.includes(o))) continue;
  const bytes = fs.readFileSync(path.join(filesDir, file));
  const sr0 = nativeRate(bytes);
  const entry = { file, chrome: version, nativeRate: sr0, decodes: {} };
  // resampled decodes (the resampler is the same for every file): a few representative rates only
  const RESAMPLED = ['real_demon_24k.mp3', 'real_sfx_22k.mp3', 'real_sfx_32k_mono.mp3', 'real_nps_44k_joint_id3.mp3', 'real_bsb_48k_stereo.ogg', 'real_bsb_44k_mono.ogg', 'm25_8k_mono.mp3', 'm2_16k_mono.mp3', 'm1_48k_stereo_res.mp3', 'm1_44k_joint_res.mp3'];
  for (const rate of RESAMPLED.includes(file) ? [sr0, 48000, 44100] : [sr0]) {
    if (!rate || entry.decodes[rate]) continue;
    const r = await page.evaluate(async ([b64, rate, maxSeconds]) => {
      const bin = atob(b64), u8 = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) u8[i] = bin.charCodeAt(i);
      const ctx = new OfflineAudioContext(1, 1, rate);
      const t0 = performance.now();
      let buf;
      try { buf = await ctx.decodeAudioData(u8.buffer); } catch (e) { return { error: String(e) }; }
      const ms = performance.now() - t0;
      const keep = Math.min(buf.length, Math.round(maxSeconds * rate));
      const out = new Float32Array(keep * buf.numberOfChannels), peak = [], sumSq = [];
      for (let c = 0; c < buf.numberOfChannels; c++) {
        const d = buf.getChannelData(c);
        out.set(d.subarray(0, keep), c * keep);
        let p = 0, s = 0; for (let i = 0; i < d.length; i++) { const v = d[i]; if (Math.abs(v) > p) p = Math.abs(v); s += v * v; }
        peak.push(p); sumSq.push(s);
      }
      const u = new Uint8Array(out.buffer); let s = '';
      for (let i = 0; i < u.length; i += 0x8000) s += String.fromCharCode.apply(null, u.subarray(i, i + 0x8000));
      return { length: buf.length, channels: buf.numberOfChannels, sampleRate: buf.sampleRate, kept: keep, peak, sumSq, ms, data: btoa(s) };
    }, [bytes.toString('base64'), rate, rate === sr0 ? MAX_SECONDS : MAX_SECONDS_RESAMPLED]);
    if (r.error) { console.log(`${file.padEnd(30)} @${rate}: ${r.error}`); entry.decodes[rate] = { error: r.error }; continue; }
    fs.writeFileSync(path.join(outDir, `${file}@${rate}.f32.gz`), zlib.gzipSync(Buffer.from(r.data, 'base64'), { level: 9 }));
    delete r.data;
    entry.decodes[rate] = r;
    console.log(`${file.padEnd(30)} @${String(rate).padEnd(5)} ${r.channels}ch × ${r.length} (kept ${r.kept})  ${r.ms.toFixed(1)} ms`);
  }
  index[file] = entry;
}
fs.writeFileSync(indexPath, JSON.stringify(index, null, 1));
await browser.close();
