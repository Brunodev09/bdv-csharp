// Chrome WebAudio reference numbers for tools/check_audiofx.cs (regenerate: node tools/baselines/audiofx_chrome_ref.mjs tools/baselines/audiofx_chrome_ref.json,
// with playwright-core resolvable — e.g. from the threejs-ref harness).
// Renders with OfflineAudioContext in headless Chrome: DynamicsCompressor static curve + step response,
// BiquadFilter frequency responses and impulse responses, StereoPanner / PannerNode(equalpower) gains,
// mono up-mix, start(when, offset) placement.
import { createRequire } from 'module';
const require = createRequire(process.env.PLAYWRIGHT_FROM || '/Users/brunogiannotti/dev/bdv-eng3/threejs-ref/package.json');
const { chromium } = require('playwright-core');
import fs from 'fs';

const out = process.argv[2] || 'audiofx_chrome_ref.json';
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--autoplay-policy=no-user-gesture-required'] });
const page = await browser.newPage();
await page.goto('about:blank');
const data = await page.evaluate(async () => {
  const SR = 48000;
  const R = { sampleRate: SR, userAgent: navigator.userAgent };

  // ── compressor ──
  const comp = async (settings, input, seconds) => {
    const ctx = new OfflineAudioContext(1, Math.round(seconds * SR), SR);
    const buf = ctx.createBuffer(1, input.length, SR);
    buf.copyToChannel(input, 0);
    const src = new AudioBufferSourceNode(ctx, { buffer: buf });
    const c = new DynamicsCompressorNode(ctx, settings);
    src.connect(c).connect(ctx.destination);
    src.start(0);
    const r = await ctx.startRendering();
    return r.getChannelData(0);
  };
  const settingsList = {
    webaudio_default: { threshold: -24, knee: 30, ratio: 12, attack: 0.003, release: 0.25 },
    netherreign: { threshold: -5, knee: 4, ratio: 14, attack: 0.002, release: 0.2 },
    hard: { threshold: -12, knee: 0, ratio: 20, attack: 0.001, release: 0.1 },
  };
  R.compressor = {};
  for (const [name, s] of Object.entries(settingsList)) {
    const entry = { settings: s, static: [] };
    // static curve: constant (DC) input held 1.5 s; gain at the end
    for (let db = -60; db <= 12; db += 2) {
      const a = Math.pow(10, db / 20);
      const n = Math.round(1.5 * SR);
      const x = new Float32Array(n).fill(a);
      const y = await comp(s, x, 1.5);
      entry.static.push([db, 20 * Math.log10(Math.abs(y[n - 1]) / a)]);
    }
    // step response: DC 0.02 for 0.25 s, 1.0 for 0.5 s, 0.02 for 1.25 s -> gain every 32 frames
    {
      const n = 2 * SR, x = new Float32Array(n);
      for (let i = 0; i < n; i++) { const t = i / SR; x[i] = (t >= 0.25 && t < 0.75) ? 1.0 : 0.02; }
      const y = await comp(s, x, 2);
      const g = [];
      for (let i = 0; i < n; i += 32) g.push(+(y[i] / x[Math.max(0, i - Math.round(0.006 * SR))]).toFixed(7));
      entry.stepGain = g;
      entry.stepInput = 'dc 0.02 | 1.0 @0.25-0.75 s | 0.02';
    }
    // a sine burst: 440 Hz, -30 dBFS / 0 dBFS burst 0.3..0.8 s; decimated output samples (every 7th)
    {
      const n = Math.round(1.5 * SR), x = new Float32Array(n);
      for (let i = 0; i < n; i++) { const t = i / SR; const a = (t >= 0.3 && t < 0.8) ? 1.0 : 0.0316; x[i] = a * Math.sin(2 * Math.PI * 440 * t); }
      const y = await comp(s, x, 1.5);
      const d = [];
      for (let i = 0; i < n; i += 7) d.push(+y[i].toFixed(7));
      entry.sineDecim7 = d;
    }
    R.compressor[name] = entry;
  }

  // ── biquads ──
  const freqs = new Float32Array(48);
  for (let i = 0; i < 48; i++) freqs[i] = 20 * Math.pow(1000, i / 47);
  R.biquadFreqs = Array.from(freqs);
  const bq = [
    ['lowpass', 1000, 1, 0], ['lowpass', 1000, 12, 0], ['lowpass', 300, -3, 0], ['lowpass', 8000, 1, 0],
    ['highpass', 200, 1, 0], ['highpass', 2000, 6, 0], ['bandpass', 1000, 2, 0], ['notch', 1000, 4, 0],
    ['peaking', 2500, 1.5, 9], ['lowshelf', 300, 1, -9], ['highshelf', 4000, 1, 6], ['allpass', 1000, 1, 0],
  ];
  R.biquad = [];
  const ctx0 = new OfflineAudioContext(1, 128, SR);
  for (const [type, f, Q, gain] of bq) {
    const node = new BiquadFilterNode(ctx0, { type, frequency: f, Q, gain });
    const mag = new Float32Array(48), ph = new Float32Array(48);
    node.getFrequencyResponse(freqs, mag, ph);
    // impulse response (first 256 samples)
    const ctx = new OfflineAudioContext(1, 256, SR);
    const b = ctx.createBuffer(1, 256, SR); b.getChannelData(0)[0] = 1;
    const s = new AudioBufferSourceNode(ctx, { buffer: b });
    const n2 = new BiquadFilterNode(ctx, { type, frequency: f, Q, gain });
    s.connect(n2).connect(ctx.destination); s.start(0);
    const r = await ctx.startRendering();
    R.biquad.push({ type, frequency: f, Q, gain, magDb: Array.from(mag).map(m => +(20 * Math.log10(Math.max(m, 1e-12))).toFixed(4)), impulse: Array.from(r.getChannelData(0)).map(v => +v.toFixed(8)) });
  }

  // ── panning ──
  const stereoOut = async (build) => {
    const ctx = new OfflineAudioContext(2, 2048, SR);
    const c = new ConstantSourceNode(ctx, { offset: 1 });
    build(ctx, c).connect(ctx.destination);
    c.start(0);
    const r = await ctx.startRendering();
    return [r.getChannelData(0)[2000], r.getChannelData(1)[2000]];
  };
  R.stereoPanner = [];
  for (let p = -1; p <= 1.0001; p += 0.125) {
    const [l, r] = await stereoOut((ctx, c) => c.connect(new StereoPannerNode(ctx, { pan: p })));
    R.stereoPanner.push([+p.toFixed(3), l, r]);
  }
  R.monoUpmix = await stereoOut((ctx, c) => c.connect(new GainNode(ctx, { gain: 1 })));
  // StereoPanner on a STEREO input: rows [pan, L(from L), R(from L), L(from R), R(from R)]
  R.stereoPannerStereo = [];
  for (let p = -1; p <= 1.0001; p += 0.25) {
    const row = [+p.toFixed(3)];
    for (const side of [0, 1]) {
      const ctx = new OfflineAudioContext(2, 2048, SR);
      const b = ctx.createBuffer(2, 2048, SR); b.getChannelData(side).fill(1);
      const s = new AudioBufferSourceNode(ctx, { buffer: b });
      s.connect(new StereoPannerNode(ctx, { pan: p })).connect(ctx.destination); s.start(0);
      const r = await ctx.startRendering();
      row.push(r.getChannelData(0)[1000], r.getChannelData(1)[1000]);
    }
    R.stereoPannerStereo.push(row);
  }
  R.equalPower = [];
  for (const [az, dist] of [[0, 1], [30, 1], [60, 1], [90, 1], [120, 1], [180, 1], [-45, 1], [-150, 1], [30, 4], [-90, 10]]) {
    const a = az * Math.PI / 180;
    const [l, r] = await stereoOut((ctx, c) => {
      const pn = new PannerNode(ctx, { panningModel: 'equalpower', distanceModel: 'inverse', refDistance: 1, maxDistance: 10000, rolloffFactor: 1,
        positionX: Math.sin(a) * dist, positionY: 0, positionZ: -Math.cos(a) * dist });
      c.connect(pn); return pn;
    });
    R.equalPower.push([az, dist, l, r]);
  }

  // ── scheduling ──
  {
    const ctx = new OfflineAudioContext(1, SR, SR);
    const b = ctx.createBuffer(1, SR / 2, SR); b.getChannelData(0)[0] = 1; b.getChannelData(0)[12000] = 0.5;
    const s1 = new AudioBufferSourceNode(ctx, { buffer: b }); s1.connect(ctx.destination); s1.start(0.01);           // frame 480
    const s2 = new AudioBufferSourceNode(ctx, { buffer: b }); s2.connect(ctx.destination); s2.start(0.1, 0.2);      // impulse 12000 -> 4800 + 2400
    const r = await ctx.startRendering();
    const d = r.getChannelData(0), hits = [];
    for (let i = 0; i < d.length; i++) if (Math.abs(d[i]) > 1e-4) hits.push([i, +d[i].toFixed(5)]);
    R.schedule = { note: 'impulse buffer (1 @0, 0.5 @12000): s1.start(0.01); s2.start(0.1, 0.2)', hits };
  }
  return R;
});
fs.writeFileSync(out, JSON.stringify(data));
console.log('wrote', out, (fs.statSync(out).size / 1024).toFixed(0), 'KB', data.userAgent);
await browser.close();
