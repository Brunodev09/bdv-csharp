// CPU cost of Chrome's HRTF panner in headless Chrome: N noise voices, each through a PannerNode('HRTF') whose position
// moves every 256 frames, rendered by an OfflineAudioContext (48 kHz, 2 s); min of 3 renders. The same scene as
// sketches/spatial_bench.cs, for comparing under the same machine load:
//   node tools/baselines/webaudio/bench_chrome_hrtf.mjs [voices ...]
import { createRequire } from 'module';
const require = createRequire(process.env.PLAYWRIGHT_FROM || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus/package.json');
const { chromium } = require('playwright-core');
const counts = process.argv.slice(2).length ? process.argv.slice(2).map(Number) : [16, 64];
const browser = await chromium.launch({ channel: 'chrome', headless: true });
const page = await browser.newPage();
await page.goto('about:blank');
for (const voices of counts) {
  const ms = await page.evaluate(async (voices) => {
    const SR = 48000, n = SR * 2;
    let best = 1e9;
    for (let rep = 0; rep < 3; rep++) {
      const oc = new OfflineAudioContext(2, n, SR);
      const buf = oc.createBuffer(1, n, SR), d = buf.getChannelData(0);
      let s = 5; for (let i = 0; i < n; i++) { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; d[i] = (s / 4294967296 * 2 - 1) * 0.1; }
      for (let v = 0; v < voices; v++) {
        const src = oc.createBufferSource(); src.buffer = buf;
        const p = oc.createPanner(); p.panningModel = 'HRTF';
        for (let q = 0; q < n / 256; q++) { const t = q * 256 / SR, a = (v * 5.6 + q * 0.3) * Math.PI / 180; p.positionX.setValueAtTime(3 * Math.sin(a), t); p.positionZ.setValueAtTime(-3 * Math.cos(a), t); }
        src.connect(p).connect(oc.destination); src.start(0);
      }
      const t0 = performance.now();
      await oc.startRendering();
      best = Math.min(best, (performance.now() - t0) / 2);
    }
    return best;
  }, voices);
  console.log(`Chrome ${browser.version()}: ${voices} moving HRTF panners: ${ms.toFixed(1)} ms CPU per second of audio`);
}
await browser.close();
