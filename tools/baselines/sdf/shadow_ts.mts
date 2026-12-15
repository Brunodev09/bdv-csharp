// Reference for tools/check_sdf.cs: builds MALLEUS's Crouching Shadow with the TypeScript kit (V8) and writes
//   shadow_<tag>_{body,head,teeth}.bin   u32 vertexCount, u32 indexCount, f32 pos[3n], normal[3n], color[3n], uv[2n], u32 index[]
//   shadow_<tag>.json                    counts, bounds, timings (ms per repeat), heap / rss (MB)
//
//   node --import ./ts_register.mjs shadow_ts.mts <res> <repeats> <tag> [outDir]
// The game source is read in place (never modified): MALLEUS = /Users/brunogiannotti/Desktop/Work/bdv-architect/malleus.
import fs from 'node:fs';
import path from 'node:path';
const MAL = process.env.MALLEUS ?? '/Users/brunogiannotti/Desktop/Work/bdv-architect/malleus';
const { shadowParts } = await import(MAL + '/src/session/shadowmodel.ts');
const res = Number(process.argv[2] ?? 0.0095), reps = Number(process.argv[3] ?? 1), tag = process.argv[4] ?? 'ref';
const outDir = process.argv[5] ?? path.dirname(new URL(import.meta.url).pathname);
let parts: any; const times: number[] = [];
for (let r = 0; r < reps; r++) { const t0 = performance.now(); parts = shadowParts(res); times.push(performance.now() - t0); }
const stats: any = { res, engine: 'node ' + process.version, times };
for (const [k, g] of Object.entries(parts) as any) {
  const p = g.getAttribute('position'); g.computeBoundingBox(); const idx = g.getIndex();
  stats[k] = { verts: p.count, tris: (idx ? idx.count : p.count) / 3, min: g.boundingBox.min.toArray(), max: g.boundingBox.max.toArray() };
  const bufs: ArrayBufferView[] = [new Uint32Array([p.count, idx ? idx.count : 0])];
  for (const n of ['position', 'normal', 'color']) bufs.push(new Float32Array(g.getAttribute(n).array));
  bufs.push(g.getAttribute('uv') ? new Float32Array(g.getAttribute('uv').array) : new Float32Array(p.count * 2));
  if (idx) bufs.push(new Uint32Array(idx.array));
  fs.writeFileSync(path.join(outDir, `shadow_${tag}_${k}.bin`), Buffer.concat(bufs.map(b => Buffer.from(b.buffer, b.byteOffset, b.byteLength))));
}
const mu = process.memoryUsage(); stats.heapMB = mu.heapUsed / 1048576; stats.rssMB = mu.rss / 1048576;
fs.writeFileSync(path.join(outDir, `shadow_${tag}.json`), JSON.stringify(stats, null, 1));
console.log(JSON.stringify(stats));
