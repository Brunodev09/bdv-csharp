// larger Map/Set workloads: many inserts/deletes, order after churn, numeric keys
const m = new Map<number, number>();
for (let i = 0; i < 5000; i++) m.set((i * 7919) % 10007, i);
for (let i = 0; i < 5000; i += 3) m.delete((i * 7919) % 10007);
for (let i = 0; i < 100; i++) m.set(i * 1000003 % 10007, -i);
let sum = 0, h = 0;
for (const [k, v] of m) { sum += v; h = (Math.imul(h, 31) + k) | 0; }
console.log(m.size, sum, h, [...m.keys()].slice(0, 8).join(), [...m.keys()].slice(-5).join());
const s = new Set<string>();
for (let i = 0; i < 3000; i++) s.add('k' + (i % 1234));
for (let i = 0; i < 1234; i += 2) s.delete('k' + i);
console.log(s.size, [...s].slice(0, 5).join(), [...s].slice(-3).join());
const counts = new Map<number, number>();
let x = 12345;
for (let i = 0; i < 20000; i++) { x = (Math.imul(x, 1103515245) + 12345) & 0x7fffffff; const b = x % 17; counts.set(b, (counts.get(b) ?? 0) + 1); }
console.log([...counts].sort((a, b) => a[0] - b[0]).map(([k, v]) => k + ':' + v).join(' '));
