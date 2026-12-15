#!/usr/bin/env node
// Draw-call breakdown of ONE frame of a three.js page in headless Chrome (ANGLE Metal, 1600×900, uncapped), the Chrome
// side of the engine's `BDV_DRAWSTATS=1 … --bench` report: every renderer.render() call (target, scene, draw calls),
// split into the shadow-map pass and the main pass, and every draw (renderBufferDirect) by object kind and material.
//
//   node chrome_draws.mjs [--url http://localhost:5200/?quick=1&seed=7] [--warmms 5000] [--frames 3] [--out file.json]
//        [--ready "window.game && window.game.mode === 'playing'"] [--renderer "window.game.map.renderer"]
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const PW = process.env.PLAYWRIGHT_CORE || '/Users/brunogiannotti/Desktop/Work/bdv-architect/netherreign/node_modules/playwright-core/index.mjs';
const { chromium } = await import(PW);
const opt = {};
const argv = process.argv.slice(2);
for (let i = 0; i < argv.length; i++) if (argv[i].startsWith('--')) { const a = argv[i].slice(2); opt[a] = argv[i + 1] && !argv[i + 1].startsWith('--') ? argv[++i] : true; }
const URL_ = opt.url ?? 'http://localhost:5200/?quick=1&seed=7';
const WARM = +(opt.warmms ?? 5000), FRAMES = +(opt.frames ?? 3);
const READY = opt.ready ?? "window.game && window.game.mode === 'playing'";
const RENDERER = opt.renderer ?? 'window.game.map.renderer';
const FLAGS = ['--use-angle=metal', '--enable-gpu', '--ignore-gpu-blocklist', '--disable-gpu-vsync', '--disable-frame-rate-limit',
  '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows'];

const browser = await chromium.launch({ channel: 'chrome', headless: true, args: FLAGS });
const ctx = await browser.newContext({ viewport: { width: 1600, height: 900 }, deviceScaleFactor: 1 });
const page = await ctx.newPage();
await page.routeWebSocket(/./, () => {});
await page.goto(URL_, { waitUntil: 'load', timeout: 120000 });
await page.waitForFunction(READY, null, { timeout: 180000, polling: 50 });
await page.waitForTimeout(WARM);
const res = await page.evaluate(async ({ rendererExpr, frames }) => {
  const r = eval(rendererExpr);
  const info = r.info;
  const passes = [];
  let cur = null, inShadow = false;
  const label = (rt, scene) => {
    const t = rt ? `rt ${rt.width}x${rt.height}${rt.depthTexture ? '+depth' : ''}` : 'window';
    const w = scene.isScene ? `${scene.name || 'Scene'}(${scene.children.length})` : `${scene.type}:${scene.material?.name || scene.material?.type}`;
    return t + ' <- ' + w;
  };
  const origRender = r.render, origRBD = r.renderBufferDirect, sm = r.shadowMap, origShadow = sm.render;
  const bump = (o, k, n = 1) => { o[k] = (o[k] || 0) + n; };
  let rows = [];
  r.render = function (scene, camera) {
    const prev = cur;
    cur = { pass: label(r.getRenderTarget(), scene), shadow: 0, main: 0, kinds: {}, shadowKinds: {}, programs: {}, instances: 0 };
    const c0 = info.render.calls;
    try { return origRender.call(this, scene, camera); }
    finally { cur.calls = info.render.calls - c0; rows.push(cur); cur = prev; }
  };
  sm.render = function (...a) { inShadow = true; try { return origShadow.apply(this, a); } finally { inShadow = false; } };
  r.renderBufferDirect = function (camera, scene, geometry, material, object, group) {
    if (cur) {
      const kind = (object.isInstancedMesh ? 'imesh' : object.isBatchedMesh ? 'batched' : object.isSkinnedMesh ? 'skinned' : object.isPoints ? 'points' : object.isLine ? 'line' : object.isSprite ? 'sprite' : 'mesh')
        + (material.transparent ? '.transparent' : '');
      if (inShadow) { cur.shadow++; bump(cur.shadowKinds, kind); }
      else { cur.main++; bump(cur.kinds, kind); bump(cur.programs, (material.name || material.type)); if (object.isInstancedMesh) cur.instances += object.count; }
    }
    return origRBD.apply(this, arguments);
  };
  info.autoReset = false;
  const out = [];
  for (let f = 0; f < frames; f++) {
    rows = [];
    info.reset();
    await new Promise(res => requestAnimationFrame(() => requestAnimationFrame(res)));
    out.push({ calls: info.render.calls, renders: rows });
  }
  r.render = origRender; r.renderBufferDirect = origRBD; sm.render = origShadow; info.autoReset = true;
  // scene census: InstancedMeshes, meshes, by geometry/material sharing
  const scene = window.game?.map?.scene;
  let census = null;
  if (scene) {
    census = { meshes: 0, imesh: 0, imeshInstances: 0, skinned: 0, visibleMeshes: 0, geoms: new Set(), mats: new Set(), imeshGeoMat: {} };
    scene.traverseVisible(o => {
      if (o.isInstancedMesh) { census.imesh++; census.imeshInstances += o.count; const k = o.geometry.uuid.slice(0, 6) + '/' + (o.material.name || o.material.type); census.imeshGeoMat[k] = (census.imeshGeoMat[k] || 0) + 1; }
      else if (o.isSkinnedMesh) census.skinned++;
      else if (o.isMesh) census.meshes++;
    });
    census.imeshSharedGeoMat = Object.values(census.imeshGeoMat).filter(n => n > 1).reduce((s, n) => s + n, 0);
    // opaque runs three draws back to back: (renderOrder, material.id, variant) → how many objects, how many distinct geometries
    const runs = new Map();
    scene.traverseVisible(o => {
      if (!(o.isMesh || o.isPoints || o.isLine)) return;
      const mats = Array.isArray(o.material) ? o.material : [o.material];
      for (const m of mats) {
        if (!m || !m.visible || m.transparent) continue;
        const v = (o.isInstancedMesh ? 2 : 0) + (o.isSkinnedMesh ? 1 : 0);
        const k = `${o.renderOrder}|${m.id}|${v}|${m.type}${m.onBeforeCompile && m.onBeforeCompile.toString() !== '() => {}' ? '+obc' : ''}${m.isShaderMaterial ? '+shader' : ''}|${m.side}`;
        let r = runs.get(k); if (!r) runs.set(k, r = { n: 0, geos: new Set(), inst: 0, hooks: 0, cast: 0, verts: 0, idx: 0, uverts: 0 });
        r.n++; if (!r.geos.has(o.geometry.id)) r.uverts += o.geometry.attributes.position.count; r.geos.add(o.geometry.id); if (o.isInstancedMesh) r.inst += o.count;
        const copies = o.isInstancedMesh ? o.count : o.isBatchedMesh ? 0 : 1;
        r.verts += o.geometry.attributes.position.count * copies; r.idx += (o.geometry.index ? o.geometry.index.count : o.geometry.attributes.position.count) * copies; if (o.onBeforeRender && o.onBeforeRender.toString().length > 20) r.hooks++; if (o.castShadow) r.cast++;
      }
    });
    census.opaqueRuns = runs.size;
    census.totalVerts = [...runs.values()].reduce((s, r) => s + r.verts, 0); census.totalIdx = [...runs.values()].reduce((s, r) => s + r.idx, 0); census.uniqueVerts = [...runs.values()].reduce((s, r) => s + r.uverts, 0);
    census.runs = [...runs.entries()].map(([k, r]) => ({ k, n: r.n, geos: r.geos.size, inst: r.inst, hooks: r.hooks, cast: r.cast, verts: r.verts, idx: r.idx })).sort((a, b) => b.n - a.n).slice(0, 40);
    census.imeshDistinctGeoMat = Object.keys(census.imeshGeoMat).length;
    delete census.geoms; delete census.mats; delete census.imeshGeoMat;
  }
  return { frames: out, census };
}, { rendererExpr: RENDERER, frames: FRAMES });
await browser.close();
const outFile = opt.out ?? path.join(HERE, 'results', 'chrome_draws.json');
fs.mkdirSync(path.dirname(outFile), { recursive: true });
fs.writeFileSync(outFile, JSON.stringify(res, null, 1));
const f = res.frames[res.frames.length - 1];
console.log(`calls ${f.calls}`);
for (const p of f.renders) console.log(`  ${p.pass}: calls ${p.calls} (shadow ${p.shadow}, main ${p.main}, imesh instances ${p.instances}) main ${JSON.stringify(p.kinds)} shadow ${JSON.stringify(p.shadowKinds)}`);
console.log('census', JSON.stringify(res.census));
