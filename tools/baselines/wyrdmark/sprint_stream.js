// [wyrdmark-streaming] Chrome baseline for docs/native/streaming.md §7, run from the wyrdmark folder:
//   node src/qa/tools/perf.mjs "/?quick=1&biome=gloam&tod=12" ~/dev/bdv-csharp/tools/baselines/wyrdmark/sprint_stream.js --out=res.json
// [wyrdmark-streaming] main-thread streaming cost per frame while the player sprints (scripted input), for the native comparison.
// Per rAF frame: terrain.update + terrain.onWorker (worker replies: buildMesh, veg onZone) + veg.fill (+ the whole tick for context).
await qa.instrument();
const d = dbg;
const now = () => performance.now();
let cur = 0, curT = 0, curW = 0, curF = 0;
const W = (obj, key, tag) => { if (!obj || typeof obj[key] !== 'function') return false; const f = obj[key]; obj[key] = function (...a) { const t0 = now(); try { return f.apply(this, a); } finally { const dt = now() - t0; cur += dt; if (tag === 'u') curT += dt; else if (tag === 'w') curW += dt; else curF += dt; } }; return true; };
const wrapped = { update: W(d.TERRAIN, 'update', 'u'), onWorker: W(d.TERRAIN, 'onWorker', 'w'), fill: qa.veg ? W(qa.veg.VEG, 'fill', 'f') : false };
await qa.settle(40);
const per = [], perT = [], perW = [], perF = [], raf = [];
let rec = false, last = 0;
const loop = t => { if (d.p) d.p.stamina = d.p.maxStamina; if (rec) { per.push(cur); perT.push(curT); perW.push(curW); perF.push(curF); if (last) raf.push(t - last); } last = t; cur = curT = curW = curF = 0; requestAnimationFrame(loop); };
requestAnimationFrame(loop);
const SEC = +(window.__sprintSec || 25);
const p0 = d.p.pos.clone();
d.CAM.yaw = 0.62; d.p.yaw = 0.62;
d.IN.sim('forward', true); d.IN.sim('run', true);
await qa.sleep(1500);   // up to speed
rec = true; const t0 = now();
await qa.sleep(SEC * 1000);
rec = false;
d.IN.sim('forward', false); d.IN.sim('run', false);
const dist = d.p.pos.distanceTo(p0);
const pct = (a, q) => { const s = [...a].sort((x, y) => x - y); return s.length ? +s[Math.min(s.length - 1, Math.floor(q * s.length))].toFixed(3) : null; };
const avg = a => a.length ? +(a.reduce((x, y) => x + y, 0) / a.length).toFixed(3) : null;
return { wrapped, frames: per.length, seconds: +((now() - t0) / 1000).toFixed(1), metres: +dist.toFixed(0), speed: +(dist / ((now() - t0) / 1000 + 1.5)).toFixed(2),
  streamMs: { avg: avg(per), p50: pct(per, 0.5), p95: pct(per, 0.95), p99: pct(per, 0.99), max: pct(per, 1), over2ms: per.filter(x => x > 2).length, over8ms: per.filter(x => x > 8).length },
  terrainUpdate: { avg: avg(perT), p99: pct(perT, 0.99), max: pct(perT, 1) }, workerReplies: { avg: avg(perW), p99: pct(perW, 0.99), max: pct(perW, 1) }, vegFill: { avg: avg(perF), p99: pct(perF, 0.99), max: pct(perF, 1) },
  rafMs: { p50: pct(raf, 0.5), p99: pct(raf, 0.99) }, terrain: d.TERRAIN.stats ? (({ nodes, shown, queue }) => ({ nodes, shown, queue }))(d.TERRAIN.stats()) : null };
