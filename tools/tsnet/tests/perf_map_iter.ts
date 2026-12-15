// Map / Set iteration while the table is compacted or cleared under the iterator (tsnet: iterators need no disposal;
// a compaction leaves a record of the removed slots that live iterators map their position through) — every visit
// order must stay JS's.

// 1. delete most entries during the loop (forces compactions mid-iteration), keep adding new ones
const m = new Map<number, number>();
for (let i = 0; i < 200; i++) m.set(i, i * 2);
const visited: number[] = [];
for (const [k, v] of m) {
  visited.push(k);
  if (k % 10 === 0) for (let j = k + 1; j < k + 9; j++) m.delete(j);   // removes entries ahead of the iterator
  if (k === 50) for (let j = 0; j < 50; j++) m.delete(j);               // and behind it
  if (k === 120) { m.set(1000, 1); m.set(1001, 2); m.delete(1000); }
  if (v < 0) break;
}
console.log(visited.length, visited.slice(0, 12).join(), visited.slice(-6).join(), m.size, [...m.keys()].slice(0, 5).join());

// 2. a string-keyed map: delete the current entry and re-add it (moves to the end: visited again once)
const sm = new Map<string, number>();
for (let i = 0; i < 60; i++) sm.set('k' + i, i);
const order: string[] = [];
let readded = 0;
for (const k of sm.keys()) {
  order.push(k);
  if (sm.get(k)! < 40) sm.delete(k);
  if (k === 'k5' && readded++ === 0) { sm.delete('k5'); sm.set('k5', 99); }
}
console.log(order.length, order.slice(0, 8).join(), order.slice(-4).join(), sm.size, [...sm.entries()].slice(0, 3).join(';'));

// 3. nested loops over the same set, the inner one deleting
const s = new Set<number>();
for (let i = 0; i < 80; i++) s.add(i);
let pairs = 0, outerSeen = 0;
for (const a of s) {
  outerSeen++;
  for (const b of s) { if (b > a && b % (a + 2) === 0) s.delete(b); pairs++; if (pairs > 100000) break; }
}
console.log(outerSeen, pairs, s.size, [...s].slice(0, 10).join());

// 4. clear inside the loop, then refill (the iterator continues with the new entries only)
const c = new Map<number, string>([[1, 'a'], [2, 'b'], [3, 'c']]);
const cv: string[] = [];
for (const [k, v] of c) {
  cv.push(`${k}${v}`);
  if (k === 2) { c.clear(); for (let i = 10; i < 50; i++) c.set(i, 'n'); for (let i = 10; i < 45; i++) c.delete(i); }
  if (cv.length > 30) break;
}
console.log(cv.join(' '), c.size);

// 5. a break leaves no trace: later compactions and loops behave
const b = new Map<number, number>();
for (let i = 0; i < 100; i++) b.set(i, i);
for (const [k] of b) if (k === 3) break;
for (let i = 0; i < 90; i++) b.delete(i);
for (let i = 200; i < 260; i++) b.set(i, i);
let bs = 0, bn = 0;
for (const [k, v] of b) { bs += k * v; bn++; }
console.log(bn, bs, b.size);

// 6. manual iterators (values() / entries()) suspended across mutations
const it = new Map<number, string>();
for (let i = 0; i < 40; i++) it.set(i, 'v' + i);
const vi = it.values();
const first = [vi.next().value, vi.next().value];
for (let i = 0; i < 35; i++) it.delete(i);   // compaction while the iterator is suspended at entry 1
it.set(500, 'late');
const rest: string[] = [];
for (let r = vi.next(); !r.done; r = vi.next()) rest.push(r.value!);
console.log(first.join(), rest.join(), it.size);

// 7. forEach deleting ahead and adding
const fe = new Map<number, number>();
for (let i = 0; i < 70; i++) fe.set(i, i);
const fv: number[] = [];
fe.forEach((v, k) => { fv.push(k); if (k < 40) fe.delete(k + 1); if (k === 60) fe.set(100, 0); });
console.log(fv.length, fv.slice(0, 6).join(), fv.slice(-3).join(), fe.size);

// 8. a set iterated by two interleaved manual iterators while it is compacted
const ss = new Set<string>();
for (let i = 0; i < 50; i++) ss.add('s' + i);
const i1 = ss.values(), i2 = ss.values();
const got: string[] = [];
for (let n = 0; n < 60; n++) {
  const r1 = i1.next(); if (!r1.done) { got.push(r1.value); if (n % 3 === 0) ss.delete('s' + (n + 20)); }
  const r2 = i2.next(); if (!r2.done && n % 2 === 0) got.push('|' + r2.value);
}
console.log(got.length, got.slice(0, 8).join(), got.slice(-5).join(), ss.size);
