// Min-of-N decodeAudioData time in headless Chrome (at each file's own rate), for comparing against the native
// decoders under the same machine load:  node tools/baselines/codecs/bench_chrome.mjs [N] [file ...]
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
import { fileURLToPath } from 'url';
const here = path.dirname(fileURLToPath(import.meta.url));
const require = createRequire(process.env.PLAYWRIGHT_FROM || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus/package.json');
const { chromium } = require('playwright-core');
const N = +(process.argv[2] || 30);
const files = process.argv.slice(3).length ? process.argv.slice(3) : ['real_demon_24k.mp3', 'real_angel_24k.mp3', 'real_sfx_32k_stereo.mp3', 'real_nps_44k_joint_id3.mp3', 'm1_44k_joint_res.mp3', 'real_bsb_48k_mono.ogg', 'real_bsb_48k_stereo.ogg'];
const index = JSON.parse(fs.readFileSync(path.join(here, 'chrome/index.json'), 'utf8'));
const browser = await chromium.launch({ channel: 'chrome', headless: true });
const page = await browser.newPage();
await page.goto('about:blank');
const out = {};
for (const f of files) {
  const b = fs.readFileSync(path.join(here, 'files', f)), rate = index[f].nativeRate;
  const r = await page.evaluate(async ([b64, rate, N]) => {
    const bin = atob(b64), u8 = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) u8[i] = bin.charCodeAt(i);
    const ctx = new OfflineAudioContext(1, 1, rate);
    let best = 1e9, sec = 0;
    for (let i = 0; i < N; i++) { const t0 = performance.now(); const buf = await ctx.decodeAudioData(u8.buffer.slice(0)); best = Math.min(best, performance.now() - t0); sec = buf.duration; }
    return { best, sec };
  }, [b.toString('base64'), rate, N]);
  out[f] = r;
  console.log(`${f.padEnd(28)} ${r.sec.toFixed(2).padStart(6)} s audio: ${r.best.toFixed(2).padStart(7)} ms (Chrome min of ${N})`);
}
fs.writeFileSync(path.join(here, 'chrome/bench.json'), JSON.stringify({ chrome: browser.version(), N, results: out }, null, 1));
await browser.close();
