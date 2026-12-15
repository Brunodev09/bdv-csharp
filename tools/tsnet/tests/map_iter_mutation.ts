// iteration while mutating: delete ahead (skipped), add during iteration (visited), delete current, clear
const m = new Map<number, string>([[1, 'a'], [2, 'b'], [3, 'c'], [4, 'd']]);
const seen: string[] = [];
for (const [k, v] of m) {
  seen.push(k + v);
  if (k === 1) m.delete(3);
  if (k === 2) m.set(5, 'e');
  if (k === 4) m.delete(4);
  if (k === 5) m.set(1, 'A');
}
console.log(seen.join(' '), [...m].map(([k, v]) => k + v).join(' '));
const s = new Set([1, 2, 3]);
const visited: number[] = [];
for (const x of s) { visited.push(x); if (x < 6) s.add(x + 3); if (x === 2) s.delete(1); }
console.log(visited.join(), [...s].join());
const fe = new Map([['x', 1], ['y', 2]]);
const log: string[] = [];
fe.forEach((v, k, map) => { log.push(`${k}=${v}/${map.size}`); if (k === 'x') map.set('z', 3); });
console.log(log.join(' '));
const s2 = new Set(['a', 'b', 'c']);
const out: string[] = [];
s2.forEach((v, v2, set) => { out.push(v + v2); if (v === 'a') { set.delete('b'); set.add('b'); } });
console.log(out.join());
const m3 = new Map([[1, 1], [2, 2], [3, 3]]);
const it = m3.keys();
console.log(it.next().value);
m3.clear();
m3.set(9, 9);
console.log(JSON.stringify(it.next()), JSON.stringify(it.next()));
const s4 = new Set([1, 2, 3, 4, 5, 6]);
for (const x of s4) if (x % 2 === 0) s4.delete(x);
console.log([...s4].join());
const m5 = new Map<string, number>([['a', 1]]);
let n = 0;
for (const [k] of m5) { if (n++ < 5) { m5.delete(k); m5.set(k, n); } }
console.log(n, JSON.stringify([...m5]));
