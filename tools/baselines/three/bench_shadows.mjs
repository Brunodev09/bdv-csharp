// [shadows] three.js r186 shadow cost in Chrome, for the perf report of tools/check_shadows.cs / docs/native/shadows.md:
// the perf scene of pages/shadows.js (N boxes, 3000 swaying instanced leaf cards, 12 skinned tubes, SunLight 2 cascades
// of 2048², 2 cube-shadowed point lights of 512²) at 1280×720, dpr 1, measured in the page:
//   frame   = renderer.render + a 1-pixel readPixels (waits for the GPU): median ms, shadows on and off
//   shadow  = renderer.shadowMap.render alone, GPU-synchronised before and after: median ms
//   memory  = bytes of the shadow render targets (three allocates an RGBA8 colour texture next to each depth texture)
//
//   node tools/baselines/three/bench_shadows.mjs [n=4000] [frames=200] [nopoint=0]
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
const MODULES = process.env.THREE_REF_MODULES || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules';
const require = createRequire(MODULES + '/');
const { chromium } = require('playwright-core');
const here = path.dirname(new URL(import.meta.url).pathname);
const threeRoot = MODULES + '/three';
const opt = Object.fromEntries(process.argv.slice(2).map(a => a.split('=')));
const N = +(opt.n || 4000), FRAMES = +(opt.frames || 200), NOPOINT = opt.nopoint === '1' ? 1 : 0;
const [W, H] = [1280, 720];
const index = `<!doctype html><html><head><meta charset="utf-8">
<style>html,body{margin:0;height:100%;background:#000;overflow:hidden}canvas{display:block}</style>
<script type="importmap">{ "imports": { "three": "/three/build/three.module.js", "three/addons/": "/three/examples/jsm/", "three/examples/jsm/": "/three/examples/jsm/" } }</script>
</head><body><script type="module">
import * as THREE from 'three';
const params = new URLSearchParams(location.search);
const renderer = new THREE.WebGLRenderer({ antialias: false });
renderer.setPixelRatio(1); renderer.setSize(innerWidth, innerHeight);
document.body.appendChild(renderer.domElement);
const scene = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(50, innerWidth / innerHeight, 0.1, 500);
const mod = await import('/pages/shadows.js');
await mod.default({ THREE, renderer, scene, camera, params, onFrame: () => {} });
window.__ctx = { THREE, renderer, scene, camera };
window.__ready = true;
</script></body></html>`;
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist'] });
const page = await browser.newPage({ viewport: { width: W, height: H } });
page.on('pageerror', e => console.error('pageerror', e.message));
await page.route('http://bdv.test/**', r => {
  const u = new URL(r.request().url());
  if (u.pathname === '/') return r.fulfill({ status: 200, contentType: 'text/html', body: index });
  let file = null;
  if (u.pathname.startsWith('/three/')) file = path.join(threeRoot, u.pathname.slice('/three/'.length));
  else if (u.pathname.startsWith('/pages/')) file = path.join(here, 'pages', u.pathname.slice('/pages/'.length));
  if (!file || !fs.existsSync(file)) return r.fulfill({ status: 404, body: 'not found' });
  return r.fulfill({ status: 200, contentType: 'text/javascript', body: fs.readFileSync(file) });
});
await page.goto(`http://bdv.test/?perf=1&n=${N}&nopoint=${NOPOINT}`, { waitUntil: 'load' });
await page.waitForFunction(() => window.__ready === true, null, { timeout: 120000 });
const result = await page.evaluate(async (FRAMES) => {
  const { renderer, scene, camera } = window.__ctx;
  const gl = renderer.getContext();
  const px = new Uint8Array(4);
  const sync = () => gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, px);
  const median = a => { const s = [...a].sort((x, y) => x - y); return s[Math.floor(s.length / 2)]; };
  const sm = renderer.shadowMap;
  const orig = sm.render.bind(sm);
  let shadowT = [];
  sm.render = (lights, sc, cam) => { sync(); const t0 = performance.now(); orig(lights, sc, cam); sync(); shadowT.push(performance.now() - t0); };
  const run = (on) => {
    sm.enabled = on; scene.traverse(o => { if (o.material) o.material.needsUpdate = true; });
    for (let i = 0; i < 30; i++) { renderer.render(scene, camera); sync(); }
    shadowT = [];
    const t = [];
    for (let i = 0; i < FRAMES; i++) { const t0 = performance.now(); renderer.render(scene, camera); sync(); t.push(performance.now() - t0); }
    return { frame: median(t), shadow: shadowT.length ? median(shadowT) : 0 };
  };
  const on = run(true);
  let bytes = 0, maps = 0;
  scene.traverse(o => {
    const m = o.shadow && o.shadow.map; if (!m) return;
    const faces = m.isWebGLCubeRenderTarget ? 6 : 1;
    bytes += m.width * m.height * faces * (4 + 4); maps++;   // RGBA8 colour + 32-bit depth
  });
  // the frame with the shadow pass but without its synchronisation (CPU time of renderer.render, no GPU wait)
  sm.render = orig;
  sm.enabled = true; scene.traverse(o => { if (o.material) o.material.needsUpdate = true; });
  for (let i = 0; i < 20; i++) { renderer.render(scene, camera); sync(); }
  const cpu = [];
  for (let i = 0; i < FRAMES; i++) { const t0 = performance.now(); renderer.render(scene, camera); cpu.push(performance.now() - t0); sync(); }
  sm.render = (lights, sc, cam) => { sync(); const t0 = performance.now(); orig(lights, sc, cam); shadowT.push(performance.now() - t0); };
  shadowT = [];
  for (let i = 0; i < FRAMES; i++) { renderer.render(scene, camera); sync(); }
  const shadowCpu = median(shadowT);
  sm.render = (lights, sc, cam) => { sync(); const t0 = performance.now(); orig(lights, sc, cam); shadowT.push(performance.now() - t0); };
  const off = run(false);
  return { on, off, renderCpu: median(cpu), shadowCpu, mapBytes: bytes, maps, info: renderer.info.render };
}, FRAMES);
console.log('[bench-three] ' + JSON.stringify({ n: N, frames: FRAMES, nopoint: NOPOINT, ...result }));
await browser.close();
