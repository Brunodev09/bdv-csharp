// three.js r186 (V8) timings for the geometry utilities, the reference tools/check_geometry.cs compares the engine with.
//   node tools/baselines/geometry/perf_three.mjs        → perf_three.json
// Same workloads as the gate: a 65,536-triangle torus knot (TorusKnotGeometry(1, 0.3, 512, 64)); 1000 rays at it
// (Raycaster.intersectObject: all hits, sorted); MeshSurfaceSampler build + 100,000 samples; one 0.5 m DecalGeometry.
import fs from 'node:fs';
import path from 'node:path';
const MODULES = process.env.THREE_REF_MODULES || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus/node_modules';
const THREE = await import(MODULES + '/three/build/three.module.js');
const { MeshSurfaceSampler } = await import(MODULES + '/three/examples/jsm/math/MeshSurfaceSampler.js');
const { DecalGeometry } = await import(MODULES + '/three/examples/jsm/geometries/DecalGeometry.js');
const best = (f, n = 5) => { let b = Infinity; for (let i = 0; i < n; i++) { const t0 = performance.now(); f(); b = Math.min(b, performance.now() - t0); } return b; };
const geo = new THREE.TorusKnotGeometry(1, 0.3, 512, 64);
const mesh = new THREE.Mesh(geo, new THREE.MeshBasicMaterial()); mesh.updateMatrixWorld();
let seed = 1; const rnd = () => ((seed = (seed * 16807) % 2147483647) / 2147483647);
const rays = []; for (let i = 0; i < 1000; i++) rays.push([new THREE.Vector3(rnd() * 3 - 1.5, rnd() * 3 - 1.5, 4), new THREE.Vector3(0, 0, -1)]);
const rc = new THREE.Raycaster(); let hits = 0;
const rayMs = best(() => { hits = 0; for (const [o, d] of rays) { rc.set(o, d); hits += rc.intersectObject(mesh).length; } }, 3);
let samp;
const buildMs = best(() => { samp = new MeshSurfaceSampler(mesh).build(); });
const p = new THREE.Vector3(), n = new THREE.Vector3();
const sampleMs = best(() => { for (let i = 0; i < 100000; i++) samp.sample(p, n); });
const pos = geo.getAttribute('position');
const dpos = new THREE.Vector3(pos.getX(1000), pos.getY(1000), pos.getZ(1000));
let decal;
const decalMs = best(() => { decal = new DecalGeometry(mesh, dpos, new THREE.Euler(0.3, 0.2, 0.1), new THREE.Vector3(0.5, 0.5, 0.5)); });
const out = { engine: 'node ' + process.version + ', three r' + THREE.REVISION, tris: geo.index.count / 3, rays: rays.length, rayHits: hits, rayMs, samplerBuildMs: buildMs, samples: 100000, sampleMs, decalMs, decalTris: decal.getAttribute('position').count / 3 };
fs.writeFileSync(path.join(path.dirname(new URL(import.meta.url).pathname), 'perf_three.json'), JSON.stringify(out, null, 1));
console.log(JSON.stringify(out));
