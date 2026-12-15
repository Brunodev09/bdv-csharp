// Cost of a three.js r186 reference page in Chrome (tools/check_pipeline.cs's comparison with the native pipeline):
// GPU ms per frame (EXT_disjoint_timer_query_webgl2 around the frame's rendering), CPU ms (the JS that records it:
// composer.render + three's traversal and WebGL calls), and the bytes of every render target the frame touched
// (colour + depth, multisampled renderbuffers and their resolve textures, as WebGL allocates them).
//
//   node tools/baselines/three/perf.mjs pipeline_composer --size 1600x900 --frames 240 [--query msaa=4]
// Prints one JSON line per page: { page, w, h, frames, gpu: {median, min}, cpu: {median, min}, targetBytes, targets }.
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
import { execSync } from 'child_process';
// CPU seconds of a process tree (the browser, its GPU and renderer processes)
// the browser process Playwright started (a child of this node process)
function chromeRoot() {
  for (const l of execSync('ps -A -o pid=,ppid=,command=').toString().split('\n')) {
    const m = l.trim().match(/^(\d+)\s+(\d+)\s+(.*)$/);
    if (m && +m[2] === process.pid && /Chrome/.test(m[3])) return +m[1];
  }
  return process.pid;
}
function treeCpu(root) {
  const rows = execSync('ps -A -o pid=,ppid=,time=').toString().trim().split('\n').map(l => l.trim().split(/\s+/));
  const kids = new Map(); const cpu = new Map();
  for (const [pid, ppid, t] of rows) {
    (kids.get(+ppid) ?? kids.set(+ppid, []).get(+ppid)).push(+pid);
    const p = t.split(':').map(Number); cpu.set(+pid, p.length === 3 ? p[0] * 3600 + p[1] * 60 + p[2] : p[0] * 60 + p[1]);
  }
  let sum = 0; const st = [root];
  while (st.length) { const p = st.pop(); sum += cpu.get(p) ?? 0; for (const k of kids.get(p) ?? []) st.push(k); }
  return sum;
}
const MODULES = process.env.THREE_REF_MODULES || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules';
const require = createRequire(MODULES + '/');
const { chromium } = require('playwright-core');
const here = path.dirname(new URL(import.meta.url).pathname);
const threeRoot = MODULES + '/three';
const argv = process.argv.slice(2);
const opt = (n, d) => { const i = argv.indexOf(n); return i >= 0 ? argv[i + 1] : d; };
const [W, H] = opt('--size', '1600x900').split('x').map(Number);
const FRAMES = +opt('--frames', '240');
const query = opt('--query', '');
const pages = argv.filter((a, i) => !a.startsWith('--') && !(i > 0 && argv[i - 1].startsWith('--')));
const index = (page) => `<!doctype html><html><head><meta charset="utf-8">
<style>html,body{margin:0;height:100%;background:#000;overflow:hidden}canvas{display:block}</style>
<script type="importmap">{ "imports": { "three": "/three/build/three.module.js", "three/addons/": "/three/examples/jsm/", "three/examples/jsm/": "/three/examples/jsm/" } }</script>
</head><body><script type="module">
import * as THREE from 'three';
const params = new URLSearchParams(location.search);
const w = innerWidth, h = innerHeight;
const renderer = new THREE.WebGLRenderer({ antialias: false });
renderer.setPixelRatio(1); renderer.setSize(w, h);
document.body.appendChild(renderer.domElement);
const scene = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(50, w / h, 0.1, 500);
camera.position.set(4, 3, 6); camera.lookAt(0, 0.5, 0);
const frameFns = []; let custom = false;
const onFrame = (fn, takesOver = false) => { frameFns.push(fn); if (takesOver) custom = true; };
const targets = new Set();
const setRT = renderer.setRenderTarget.bind(renderer);
renderer.setRenderTarget = (rt, ...a) => { if (rt) targets.add(rt); return setRT(rt, ...a); };
const mod = await import('/pages/${page}.js');
await mod.default({ THREE, renderer, scene, camera, params, onFrame });
const gl = renderer.getContext();
const ext = gl.getExtension('EXT_disjoint_timer_query_webgl2');
const pending = [], gpu = [], cpu = [];
let n = 0;
function bpp(t) { return (t.type === THREE.HalfFloatType ? 2 : t.type === THREE.FloatType ? 4 : 1) * (t.format === THREE.RedFormat ? 1 : t.format === THREE.RGFormat ? 2 : 4); }
function bytes() {
  let b = 0;
  for (const rt of targets) {
    const px = rt.width * rt.height * (rt.depth || 1), s = rt.samples || 0, c = bpp(rt.texture);
    b += px * c;                                        // the texture
    if (s > 0) b += px * c * s;                         // multisampled colour renderbuffer
    if (rt.depthTexture) b += px * 4 + (s > 0 ? px * 4 * s : 0);
    else if (rt.depthBuffer) b += px * 4 * Math.max(1, s);
  }
  return b;
}
function frame() {
  const q = ext ? gl.createQuery() : null;
  if (q) gl.beginQuery(ext.TIME_ELAPSED_EXT, q);
  const t0 = performance.now();
  for (const f of frameFns) f(1 / 60);
  if (!custom) renderer.render(scene, camera);
  const t1 = performance.now();
  if (q) gl.endQuery(ext.TIME_ELAPSED_EXT);
  pending.push({ q, cpu: t1 - t0, n: n++ });
  if (n === 30) window.__warm = performance.now();
  while (pending.length && (!pending[0].q || gl.getQueryParameter(pending[0].q, gl.QUERY_RESULT_AVAILABLE))) {
    const p = pending.shift();
    if (p.n >= 30) {   // warm-up frames don't count
      cpu.push(p.cpu);
      if (p.q && !gl.getParameter(ext.GPU_DISJOINT_EXT)) gpu.push(gl.getQueryParameter(p.q, gl.QUERY_RESULT) / 1e6);
    }
    if (p.q) gl.deleteQuery(p.q);
  }
  if (cpu.length >= ${FRAMES}) {
    const med = a => { const s = [...a].sort((x, y) => x - y); return s.length ? s[s.length >> 1] : 0; };
    const min = a => a.length ? Math.min(...a) : 0;
    window.__result = { wallMs: (performance.now() - window.__warm) / cpu.length, gpu: { median: med(gpu), min: min(gpu), n: gpu.length }, cpu: { median: med(cpu), min: min(cpu) }, targetBytes: bytes(), targets: targets.size };
    return;
  }
  requestAnimationFrame(frame);
}
requestAnimationFrame(frame);
</script></body></html>`;
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist', '--enable-webgl-draft-extensions'] });
for (const name of pages) {
  const page = await browser.newPage({ viewport: { width: W, height: H } });
  page.on('pageerror', e => console.error(`[${name}] pageerror`, e.message));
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
  await page.waitForFunction(() => window.__warm, null, { timeout: 120000, polling: 50 });
  const c0 = treeCpu(chromeRoot()), w0 = Date.now();
  await page.waitForFunction(() => window.__result, null, { timeout: 120000, polling: 50 });
  const c1 = treeCpu(chromeRoot()), w1 = Date.now();
  const r = await page.evaluate(() => window.__result);
  const frames = Math.max(1, Math.round((w1 - w0) / Math.max(1, r.wallMs)));
  console.log(JSON.stringify({ page: name + (query ? '?' + query : ''), w: W, h: H, frames: FRAMES, procCpuMsPerFrame: (c1 - c0) * 1000 / frames, ...r }));
  await page.close();
}
await browser.close();
