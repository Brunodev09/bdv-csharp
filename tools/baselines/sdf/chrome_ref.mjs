// three.js r186 / Chrome references for tools/check_sdf.cs.
//
//   node tools/baselines/sdf/chrome_ref.mjs render <tag>     three.js renders of shadow_<tag>_*.bin (written by shadow_ts.mts):
//                                                              ref_<tag>_<view>_<probe>.png, views body|head, probes normals|colors
//   node tools/baselines/sdf/chrome_ref.mjs time <res> [n]    times MALLEUS's shadowParts(res) in Chrome — on the page's main
//                                                              thread and in a module Worker (like session/shadowworker.ts) —
//                                                              through the game's running Vite server (MALLEUS_URL, default
//                                                              http://localhost:5240; read-only use: nothing is started there)
//                                                              and writes chrome_time_<res>.json
//
// Renders match sketches/sdf_demo.cs (same cameras, 800×450, no antialiasing): the probe materials write view-space
// normal × 0.5 + 0.5 or the raw vertex colour with no lighting, so the same geometry gives the same pixels in both renderers.
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
const MODULES = process.env.THREE_REF_MODULES || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus/node_modules';
const require = createRequire(MODULES + '/');
const { chromium } = require('playwright-core');
const here = path.dirname(new URL(import.meta.url).pathname);
const [mode, a1, a2] = process.argv.slice(2);
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist'] });

const VIEWS = {
  body: { pos: [1.0, 0.95, 2.5], target: [0, 0.65, 0.3] },
  head: { pos: [0.16, 1.17, 0.75], target: [0, 1.1, 0.33] },
};

if (mode === 'render') {
  const tag = a1 ?? 'ref';
  const page = await browser.newPage({ viewport: { width: 800, height: 450 } });
  page.on('console', m => console.error('[page]', m.text()));
  page.on('pageerror', e => console.error('[pageerror]', e.message));
  await page.route('http://bdv.test/**', r => {
    const u = new URL(r.request().url());
    if (u.pathname === '/') return r.fulfill({ status: 200, contentType: 'text/html', body: renderPage() });
    let file = null;
    if (u.pathname.startsWith('/three/')) file = path.join(MODULES, 'three', u.pathname.slice('/three/'.length));
    else if (u.pathname.startsWith('/bin/')) file = path.join(here, u.pathname.slice('/bin/'.length));
    if (!file || !fs.existsSync(file)) return r.fulfill({ status: 404, body: 'not found' });
    return r.fulfill({ status: 200, contentType: file.endsWith('.js') ? 'text/javascript' : 'application/octet-stream', body: fs.readFileSync(file) });
  });
  await page.goto('http://bdv.test/');
  await page.waitForFunction(() => window.__loaded === true, null, { timeout: 60000 });
  for (const view of Object.keys(VIEWS)) for (const probe of ['normals', 'colors']) {
    await page.evaluate(([tg, v, p]) => window.__show(tg, v, p), [tag, view, probe]);
    const out = path.join(here, `ref_${tag}_${view}_${probe}.png`);
    await page.screenshot({ path: out });
    console.log('saved', out);
  }
} else if (mode === 'time') {
  const res = Number(a1 ?? 0.0095), n = Number(a2 ?? 2);
  const base = process.env.MALLEUS_URL || 'http://localhost:5240';
  const page = await browser.newPage();
  page.on('console', m => console.error('[page]', m.text()));
  await page.route(base + '/__sdf_bench.html', r => r.fulfill({ status: 200, contentType: 'text/html', body: '<!doctype html><html><body>sdf bench</body></html>' }));
  await page.goto(base + '/__sdf_bench.html');
  const out = await page.evaluate(async ([res, n]) => {
    const main = [], worker = [];
    const m = await import('/src/session/shadowmodel.ts');
    for (let i = 0; i < n; i++) { const t0 = performance.now(); m.shadowParts(res); main.push(performance.now() - t0); }
    for (let i = 0; i < n; i++) {
      const w = new Worker('/src/session/shadowworker.ts', { type: 'module' });
      // warm the module graph first (import cost is not mesh cost): a tiny build, then the timed one
      await new Promise((ok) => { w.onmessage = ok; w.postMessage({ res: 0.08 }); });
      const t0 = performance.now();
      await new Promise((ok, bad) => { w.onmessage = (e) => e.data.error ? bad(e.data.error) : ok(); w.postMessage({ res }); });
      worker.push(performance.now() - t0);
      w.terminate();
    }
    return { res, main, worker, ua: navigator.userAgent, heapMB: performance.memory ? performance.memory.usedJSHeapSize / 1048576 : null };
  }, [res, n]);
  fs.writeFileSync(path.join(here, `chrome_time_${res}.json`), JSON.stringify(out, null, 1));
  console.log(JSON.stringify(out));
}
await browser.close();

function renderPage() {
  return `<!doctype html><html><head><meta charset="utf-8">
<style>html,body{margin:0;height:100%;background:#000;overflow:hidden}canvas{display:block}</style>
<script type="importmap">{ "imports": { "three": "/three/build/three.module.js" } }</script>
</head><body><script type="module">
import * as THREE from 'three';
const VIEWS = ${JSON.stringify(VIEWS)};
const renderer = new THREE.WebGLRenderer({ antialias: false, preserveDrawingBuffer: true });
renderer.setPixelRatio(1); renderer.setSize(innerWidth, innerHeight); document.body.appendChild(renderer.domElement);
const vs = 'varying vec3 vN; varying vec3 vC; attribute vec3 color; void main(){ vN = normalMatrix * normal; vC = color; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }';
const mats = {
  normals: new THREE.ShaderMaterial({ vertexShader: vs, fragmentShader: 'varying vec3 vN; varying vec3 vC; void main(){ gl_FragColor = vec4(normalize(vN) * 0.5 + 0.5, 1.0); }' }),
  colors: new THREE.ShaderMaterial({ vertexShader: vs, fragmentShader: 'varying vec3 vN; varying vec3 vC; void main(){ gl_FragColor = vec4(vC, 1.0); }' }),
};
async function load(url) {
  const buf = await (await fetch(url)).arrayBuffer();
  const u = new Uint32Array(buf, 0, 2), n = u[0], ni = u[1];
  const f = new Float32Array(buf, 8, n * 11);
  const g = new THREE.BufferGeometry();
  g.setAttribute('position', new THREE.BufferAttribute(f.slice(0, n * 3), 3));
  g.setAttribute('normal', new THREE.BufferAttribute(f.slice(n * 3, n * 6), 3));
  g.setAttribute('color', new THREE.BufferAttribute(f.slice(n * 6, n * 9), 3));
  if (ni) g.setIndex(new THREE.BufferAttribute(new Uint32Array(buf, 8 + n * 44, ni), 1));
  return g;
}
const cache = {};
window.__show = async (tag, view, probe) => {
  if (!cache[tag]) cache[tag] = { body: await load('/bin/shadow_' + tag + '_body.bin'), head: await load('/bin/shadow_' + tag + '_head.bin'), teeth: await load('/bin/shadow_' + tag + '_teeth.bin') };
  const g = cache[tag], m = mats[probe];
  const scene = new THREE.Scene(); scene.background = new THREE.Color(0, 0, 0);
  scene.add(new THREE.Mesh(g.body, m));
  const head = new THREE.Group(); head.position.set(0, 1.07, 0.29); scene.add(head);
  head.add(new THREE.Mesh(g.head, m)); head.add(new THREE.Mesh(g.teeth, m));
  const eye = new THREE.SphereGeometry(0.0078, 18, 12);
  eye.setAttribute('color', new THREE.BufferAttribute(new Float32Array(eye.getAttribute('position').count * 3).fill(1), 3));
  for (const sx of [-1, 1]) { const e = new THREE.Mesh(eye, m); e.position.set(sx * 0.034, 0.115, 0.069); head.add(e); }
  const cam = new THREE.PerspectiveCamera(40, innerWidth / innerHeight, 0.02, 50);
  cam.position.set(...VIEWS[view].pos); cam.lookAt(...VIEWS[view].target);
  renderer.render(scene, cam);
};
window.__loaded = true;
</script></body></html>`;
}
