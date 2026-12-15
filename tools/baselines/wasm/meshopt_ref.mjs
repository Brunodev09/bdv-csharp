// meshopt_ref.mjs: reference results of the npm meshoptimizer (1.1.1, its real WASM in Node) for tools/check_wasm.cs.
// Writes meshes.bin (the test meshes) and meshopt_ref.json (every API call's output, hashed + counts + error values).
//   node tools/baselines/wasm/meshopt_ref.mjs [path to node_modules/meshoptimizer]
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
const here = path.dirname(new URL(import.meta.url).pathname);
const pkg = process.argv[2] || '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus/node_modules/meshoptimizer';
const { MeshoptSimplifier: S } = await import(path.join(pkg, 'meshopt_simplifier.js'));
await S.ready;

// deterministic meshes (positions rounded to float32; the C# side reads them from meshes.bin)
function grid(nx, nz, f) {
  const pos = [], idx = [];
  for (let z = 0; z <= nz; z++) for (let x = 0; x <= nx; x++) { const u = x / nx, v = z / nz; pos.push(...f(u, v)); }
  for (let z = 0; z < nz; z++) for (let x = 0; x < nx; x++) { const a = z * (nx + 1) + x, b = a + 1, c = a + nx + 1, d = c + 1; idx.push(a, c, b, b, c, d); }
  return { pos: new Float32Array(pos), idx: new Uint32Array(idx) };
}
const meshes = {
  sphere: grid(64, 32, (u, v) => { const t = u * 2 * Math.PI, p = v * Math.PI; return [Math.sin(p) * Math.cos(t), Math.cos(p), Math.sin(p) * Math.sin(t)]; }),
  torus: grid(160, 64, (u, v) => { const t = u * 2 * Math.PI, p = v * 2 * Math.PI, R = 1 + 0.3 * Math.cos(p) + 0.05 * Math.sin(7 * t); return [R * Math.cos(t), 0.3 * Math.sin(p) + 0.05 * Math.cos(5 * t), R * Math.sin(t)]; }),
  terrain: grid(100, 100, (u, v) => [u * 10, Math.sin(u * 13) * Math.cos(v * 7) * 0.4 + Math.sin(u * 37 + v * 23) * 0.05, v * 10]),
};
// meshes.bin: [name len u8][name][nPos u32][nIdx u32][pos f32 …][idx u32 …] …
const parts = [];
for (const [name, m] of Object.entries(meshes)) {
  const nb = Buffer.from(name);
  const h = Buffer.alloc(1 + nb.length + 8); h.writeUInt8(nb.length, 0); nb.copy(h, 1); h.writeUInt32LE(m.pos.length, 1 + nb.length); h.writeUInt32LE(m.idx.length, 5 + nb.length);
  parts.push(h, Buffer.from(m.pos.buffer), Buffer.from(m.idx.buffer));
}
fs.writeFileSync(path.join(here, 'meshes.bin'), Buffer.concat(parts));

const hash = (ta) => crypto.createHash('sha256').update(Buffer.from(ta.buffer, ta.byteOffset, ta.byteLength)).digest('hex').slice(0, 16);
const out = {};
const T0 = performance.now();
for (const [name, m] of Object.entries(meshes)) {
  const r = {};
  const n = m.idx.length, vc = m.pos.length / 3;
  const t1 = performance.now();
  let [a, e] = S.simplify(m.idx, m.pos, 3, Math.floor(n / 3 * 0.1) * 3, 0.05, ['LockBorder']);
  r.simplifyMs = performance.now() - t1;
  r.simplify = [a.length, hash(a), e];
  [a, e] = S.simplify(m.idx, m.pos, 3, Math.floor(n / 3 * 0.25) * 3, 0.01, []);
  r.simplify2 = [a.length, hash(a), e];
  [a, e] = S.simplify(m.idx, m.pos, 3, 0, 0.2, ['ErrorAbsolute', 'Regularize']);
  r.simplify3 = [a.length, hash(a), e];
  [a, e] = S.simplifySloppy(m.idx, m.pos, 3, null, Math.floor(n / 3 * 0.1) * 3, 0.2);
  r.sloppy = [a.length, hash(a), e];
  const attr = new Float32Array(vc * 5); for (let i = 0; i < vc; i++) { attr[i * 5] = m.pos[i * 3]; attr[i * 5 + 1] = m.pos[i * 3 + 1]; attr[i * 5 + 2] = m.pos[i * 3 + 2]; attr[i * 5 + 3] = (i % 7) / 7; attr[i * 5 + 4] = (i % 3) / 3; }
  [a, e] = S.simplifyWithAttributes(m.idx, m.pos, 3, attr, 5, [0.35, 0.35, 0.35, 1.0, 0.4], null, Math.floor(n / 3 * 0.2) * 3, 0.05, []);
  r.attributes = [a.length, hash(a), e];
  const idx2 = m.idx.slice(), pos2 = m.pos.slice();
  const [cnt, e2] = S.simplifyWithUpdate(idx2, pos2, 3, new Float32Array(0), 0, [], null, Math.floor(n / 3 * 0.2) * 3, 0.05, ['Regularize']);
  r.update = [cnt, hash(idx2.subarray(0, cnt)), hash(pos2), e2];
  r.prune = (() => { const p = S.simplifyPrune(m.idx, m.pos, 3, 0.05); return [p.length, hash(p)]; })();
  r.points = (() => { const p = S.simplifyPoints(m.pos, 3, Math.floor(vc / 4)); return [p.length, hash(p)]; })();
  r.scale = S.getScale(m.pos, 3);
  r.remap = hash(S.generatePositionRemap(m.pos, 3));
  const ci = m.idx.slice(); const [rm, uniq] = S.compactMesh(ci); r.compact = [uniq, hash(rm), hash(ci)];
  out[name] = r;
}
out.totalMs = performance.now() - T0;
fs.writeFileSync(path.join(here, 'meshopt_ref.json'), JSON.stringify(out, null, 1));
console.log(JSON.stringify(out));
