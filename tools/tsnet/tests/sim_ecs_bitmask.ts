// ECS with component bitmasks, archetype queries, system ordering, entity recycling
const C = { Pos: 1 << 0, Vel: 1 << 1, Hp: 1 << 2, Ai: 1 << 3, Dead: 1 << 4 } as const;
const MAX = 32;
const mask = new Uint32Array(MAX), px = new Float64Array(MAX), py = new Float64Array(MAX), vx = new Float64Array(MAX), vy = new Float64Array(MAX), hp = new Int32Array(MAX);
const free: number[] = [];
let count = 0;
function create(m: number) { const id = free.length ? free.pop()! : count++; mask[id] = m; px[id] = py[id] = vx[id] = vy[id] = 0; hp[id] = 0; return id; }
function destroy(id: number) { mask[id] = 0; free.push(id); }
function* query(req: number, excl = 0) { for (let i = 0; i < count; i++) if ((mask[i] & req) === req && !(mask[i] & excl)) yield i; }
let seed = 77;
const rnd = () => { seed = (seed * 69069 + 1) >>> 0; return seed / 4294967296; };
for (let i = 0; i < 10; i++) { const e = create(C.Pos | C.Vel | (i % 2 ? C.Hp : 0) | (i % 3 === 0 ? C.Ai : 0)); px[e] = i; py[e] = 10 - i; vx[e] = rnd() - 0.5; vy[e] = rnd() - 0.5; hp[e] = 3 + (i % 4); }
const systems: [string, () => number][] = [
  ['ai', () => { let n = 0; for (const e of query(C.Ai | C.Vel)) { vx[e] = Math.sign(5 - px[e]) * 0.25; n++; } return n; }],
  ['move', () => { let n = 0; for (const e of query(C.Pos | C.Vel, C.Dead)) { px[e] += vx[e]; py[e] += vy[e]; n++; } return n; }],
  ['damage', () => { let n = 0; for (const e of query(C.Hp | C.Pos, C.Dead)) if (Math.abs(px[e] - 5) < 1.5) { hp[e]--; n++; if (hp[e] <= 0) mask[e] |= C.Dead; } return n; }],
  ['reap', () => { let n = 0; for (const e of [...query(C.Dead)]) { destroy(e); n++; } return n; }],
];
for (let t = 1; t <= 12; t++) {
  const counts = systems.map(([name, f]) => `${name}=${f()}`);
  if (t === 6) for (let k = 0; k < 3; k++) { const e = create(C.Pos | C.Hp); px[e] = 5; hp[e] = 1; }
  if (t % 3 === 0) console.log(t, counts.join(' '), 'alive', [...query(C.Pos)].length, 'free', free.join(','));
}
console.log([...query(C.Pos)].map(e => `${e}:${px[e].toFixed(2)},${py[e].toFixed(2)}${mask[e] & C.Hp ? ' hp' + hp[e] : ''}`).join(' | '));
console.log(Array.from(mask.subarray(0, count)).map(m => m.toString(2).padStart(5, '0')).join(' '));
