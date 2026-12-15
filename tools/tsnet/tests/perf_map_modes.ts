// Map / Set storage modes (tsnet: number keys that are small non-negative integers use a direct index, others a hash
// table; maps switch between the two as keys arrive, grow and get deleted) — every observable behaviour must stay JS's.

// 1. dense → hashed → dense again: a far key, a fraction, a negative, -0, NaN arrive late; then they are deleted
const m = new Map<number, string>();
for (let i = 0; i < 50; i++) m.set(i * 3, 'v' + i);
console.log(m.size, m.get(0), m.get(3), m.get(147), m.get(148), m.has(-0), m.get(0.5));
m.set(1e9, 'far'); m.set(2.5, 'frac'); m.set(-7, 'neg'); m.set(-0, 'negzero'); m.set(NaN, 'nan');
console.log(m.size, m.get(1e9), m.get(2.5), m.get(-7), m.get(0), m.get(-0), m.get(NaN), m.get(0 / 0), [...m.keys()].slice(-6).join());
m.delete(1e9); m.delete(2.5); m.delete(-7); m.delete(NaN);
for (let i = 1000; i < 1200; i++) m.set(i, 'g' + i);          // growth: the map may re-enter the direct index
console.log(m.size, m.get(1199), m.get(1e9), m.get(2.5), m.has(NaN), [...m.keys()].slice(0, 5).join(), [...m.keys()].slice(-3).join());
console.log(Object.is([...m.keys()][0], 0), Object.is([...m.keys()][0], -0));

// 2. insertion order survives mode switches and compaction (delete most, re-add, iterate)
const o = new Map<number, number>();
for (let i = 0; i < 300; i++) o.set((i * 7919) % 1000, i);
for (let i = 0; i < 300; i += 3) o.delete((i * 7919) % 1000);
o.set(5000000, -1); o.set(3, 3); o.set(0.25, 0.25);
for (let i = 0; i < 40; i++) o.delete((i * 31) % 1000);
let sum = 0, order = '';
for (const [k, v] of o) { sum += k * 3 + v; if (order.length < 60) order += k + ','; }
console.log(o.size, sum, order);

// 3. mutation during iteration: deleted-before-visit skipped, added visited, delete + re-add moves to the end
const it = new Map<number, string>([[1, 'a'], [2, 'b'], [3, 'c'], [4, 'd']]);
const seen: string[] = [];
for (const [k, v] of it) {
  seen.push(k + v);
  if (k === 1) { it.delete(3); it.set(1e7, 'far'); it.delete(2); it.set(2, 'B'); }
  if (k === 4) it.set(0.5, 'half');
  if (seen.length > 20) break;
}
console.log(seen.join(' '), it.size);
// clear while iterating, then add
const c2 = new Map<number, number>([[10, 1], [20, 2], [30, 3]]);
const vis: number[] = [];
for (const [k] of c2) { vis.push(k); if (k === 10) { c2.clear(); c2.set(40, 4); c2.set(-1, 5); } }
console.log(vis.join(), c2.size, [...c2.entries()].join(';'));

// 4. Set<number> with the same patterns (dedup by SameValueZero)
const s = new Set<number>();
for (let i = 0; i < 100; i++) s.add(i % 37);
s.add(-0); s.add(0); s.add(NaN); s.add(NaN); s.add(1e15); s.add(36.5);
console.log(s.size, s.has(36), s.has(37), s.has(NaN), s.has(1e15), s.has(36.5), [...s].slice(-4).join());
for (const x of s) if (x < 10) s.delete(x);
console.log(s.size, [...s].slice(0, 5).join(), s.has(5), s.has(10));

// 5. many small maps keyed by large ids (stay hashed) and a dense grid scan
const small: Map<number, number>[] = [];
for (let i = 0; i < 20; i++) { const mm = new Map<number, number>(); mm.set(100000 + i, i); mm.set(i, -i); small.push(mm); }
console.log(small.map(mm => mm.get(100000 + small.indexOf(mm))! + mm.get(small.indexOf(mm))!).join(''));
const grid = new Map<number, number[]>();
const W = 97;
for (let i = 0; i < 2000; i++) { const t = (i * 131) % (W * W); let a = grid.get(t); if (!a) { a = []; grid.set(t, a); } a.push(i); }
let found = 0, cnt = 0;
for (let y = 10; y < 60; y++) for (let x = 5; x < 70; x++) { const a = grid.get(y * W + x); if (!a) continue; cnt++; for (const id of a) found += id; }
console.log(grid.size, cnt, found, grid.get(-1), grid.get(W * W + 5), grid.get(1.5));

// 6. string / object keys keep working (hash mode only)
const sm = new Map<string, number>([['a', 1], ['', 2], ['ab', 3]]);
sm.delete('a'); sm.set('a', 4);
console.log([...sm].join('|'), sm.get(''), sm.has('b'));
class P { constructor(public n: number) {} }
const p1 = new P(1), p2 = new P(1);
const om = new Map<P, string>([[p1, 'one'], [p2, 'two']]);
console.log(om.get(p1), om.get(p2), om.size, om.get(new P(1)));
