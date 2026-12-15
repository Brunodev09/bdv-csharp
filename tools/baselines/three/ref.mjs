// three.js r186 reference captures for tools/check_three.cs (pages in ./pages, output ./ts_<name>.png).
// Self-contained: serves three from the shared harness's node_modules (read-only) through Playwright routing, so no dev
// server is needed. Same contract as threejs-ref/main.js: a page default-exports
// async ({ THREE, renderer, scene, camera, params, onFrame, addons }) and the harness renders scene/camera every frame.
//
//   node tools/baselines/three/ref.mjs pmrem [batched ...]          (800x450, aa=0, dpr 1)
//   node tools/baselines/three/ref.mjs "sun?mode=point"               (page sun.js with ?mode=point → ts_sun_point.png)
import { createRequire } from 'module';
import fs from 'fs';
import path from 'path';
// node_modules with three r186 and playwright-core (the old shared harness, ~/dev/bdv-eng3/threejs-ref, is gone: any game's
// node_modules has both; THREE_REF_MODULES overrides)
const MODULES = process.env.THREE_REF_MODULES || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules';
const require = createRequire(MODULES + '/');
const { chromium } = require('playwright-core');
const here = path.dirname(new URL(import.meta.url).pathname);
const threeRoot = MODULES + '/three';
const names = process.argv.slice(2);
const [W, H] = [800, 450];
const index = (page) => `<!doctype html><html><head><meta charset="utf-8">
<style>html,body{margin:0;height:100%;background:#000;overflow:hidden}canvas{display:block}</style>
<script type="importmap">{ "imports": { "three": "/three/build/three.module.js", "three/addons/": "/three/examples/jsm/", "three/examples/jsm/": "/three/examples/jsm/" } }</script>
</head><body><script type="module">
import * as THREE from 'three';
const params = new URLSearchParams(location.search);
const w = innerWidth, h = innerHeight;
const renderer = new THREE.WebGLRenderer({ antialias: false, preserveDrawingBuffer: true });
renderer.setPixelRatio(1);
renderer.setSize(w, h);
document.body.appendChild(renderer.domElement);
const scene = new THREE.Scene();
const camera = new THREE.PerspectiveCamera(50, w / h, 0.1, 500);
camera.position.set(4, 3, 6); camera.lookAt(0, 0.5, 0);
const frameFns = []; let custom = false;
const onFrame = (fn, takesOverRendering = false) => { frameFns.push(fn); if (takesOverRendering) custom = true; };
let frames = 0, resolved = false;
function loop() {
  for (const f of frameFns) f(1 / 60);
  if (!custom) renderer.render(scene, camera);
  if (resolved && ++frames === 8) window.__ready = true;
  requestAnimationFrame(loop);
}
const mod = await import('/pages/${page}.js');
await mod.default({ THREE, renderer, scene, camera, params, onFrame });
resolved = true;
loop();
</script></body></html>`;
const browser = await chromium.launch({ channel: 'chrome', headless: true, args: ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist'] });
for (const arg of names) {
  const [name, query = ''] = arg.split('?');
  const suffix = query ? '_' + [...new URLSearchParams(query).values()].join('_') : '';
  const page = await browser.newPage({ viewport: { width: W, height: H } });
  page.on('console', m => console.error(`[${name}]`, m.text()));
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
  await page.waitForFunction(() => window.__ready === true, null, { timeout: 60000 });
  const out = path.join(here, `ts_${name}${suffix}.png`);
  await page.screenshot({ path: out });
  console.log('saved', out);
  await page.close();
}
await browser.close();
