// Frame-time benchmark of a three.js r186 reference page in Chrome (pairs with a native --bench run of the same scene).
//   node tools/baselines/three/bench.mjs "materials2?mode=bench&count=20" [--w 1600 --h 900 --frames 300]
// Renders the page's scene N times back to back after warm-up and waits for the GPU (readPixels) — throughput ms/frame —
// and separately times renderer.render() calls (CPU submission ms/frame). Prints one JSON line.
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
const MODULES = process.env.THREE_REF_MODULES || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules';
const require = createRequire(MODULES + '/');
const { chromium } = require('playwright-core');
const here = path.dirname(new URL(import.meta.url).pathname);
const threeRoot = MODULES + '/three';
const args = process.argv.slice(2);
const opt = (n, d) => { const i = args.indexOf(n); return i >= 0 ? +args[i + 1] : d; };
const [W, H, N] = [opt('--w', 1600), opt('--h', 900), opt('--frames', 300)];
const arg = args[0];
const [name, query = ''] = arg.split('?');
const index = (page) => `<!doctype html><html><head><meta charset="utf-8">
<style>html,body{margin:0;height:100%;background:#000;overflow:hidden}canvas{display:block}</style>
<script type="importmap">{ "imports": { "three": "/three/build/three.module.js", "three/addons/": "/three/examples/jsm/" } }</script>
</head><body><script type="module">
import * as THREE from 'three';
const params = new URLSearchParams(location.search);
const renderer = new THREE.WebGLRenderer({ antialias: false, powerPreference: 'high-performance' });
renderer.setPixelRatio(1); renderer.setSize(innerWidth, innerHeight); document.body.appendChild(renderer.domElement);
const scene = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(50, innerWidth / innerHeight, 0.1, 500);
const mod = await import('/pages/${page}.js');
await mod.default({ THREE, renderer, scene, camera, params, onFrame: () => {} });
const gl = renderer.getContext(); const px = new Uint8Array(4);
for (let i = 0; i < 30; i++) (window.__benchFn || (() => renderer.render(scene, camera)))();
gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, px);
window.__bench = (n) => {
  let cpu = 0; const t0 = performance.now();
  const fn = window.__benchFn || (() => renderer.render(scene, camera));
  for (let i = 0; i < n; i++) { const a = performance.now(); fn(); cpu += performance.now() - a; }
  gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, px);
  const total = performance.now() - t0;
  return { frameMs: total / n, cpuMs: cpu / n, draws: renderer.info.render.calls, tris: renderer.info.render.triangles,
           programs: renderer.info.programs.length, textures: renderer.info.memory.textures, geometries: renderer.info.memory.geometries };
};
window.__ready = true;
</script></body></html>`;
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist', '--disable-gpu-vsync', '--disable-frame-rate-limit'] });
const page = await browser.newPage({ viewport: { width: W, height: H } });
page.on('pageerror', e => console.error('pageerror', e.message));
await page.route('http://bdv.test/**', r => {
  const u = new URL(r.request().url());
  if (u.pathname === '/') return r.fulfill({ status: 200, contentType: 'text/html', body: index(name) });
  let file = null;
  if (u.pathname.startsWith('/three/')) file = path.join(threeRoot, u.pathname.slice('/three/'.length));
  else if (u.pathname.startsWith('/pages/')) file = path.join(here, 'pages', u.pathname.slice('/pages/'.length));
  if (!file || !fs.existsSync(file)) return r.fulfill({ status: 404, body: 'not found' });
  return r.fulfill({ status: 200, contentType: file.endsWith('.js') ? 'text/javascript' : 'application/octet-stream', body: fs.readFileSync(file) });
});
await page.goto('http://bdv.test/?page=' + name + (query ? '&' + query : ''), { waitUntil: 'load' });
await page.waitForFunction(() => window.__ready === true, null, { timeout: 120000 });
const runs = [];
for (let r = 0; r < 3; r++) runs.push(await page.evaluate((n) => window.__bench(n), N));
const mem = await page.evaluate(() => performance.memory ? performance.memory.usedJSHeapSize : 0);
console.log(JSON.stringify({ page: arg, w: W, h: H, frames: N, runs, jsHeapBytes: mem }));
await browser.close();
