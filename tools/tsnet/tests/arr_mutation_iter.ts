// mutating arrays during for...of / forEach / map / for-index loops
const a = [1, 2, 3, 4, 5];
const seen1: number[] = [];
for (const x of a) { seen1.push(x); if (x === 2) a.push(99); if (x === 3) a.shift(); }
console.log(seen1.join(), a.join());
const b = [1, 2, 3, 4, 5];
const seen2: number[] = [];
b.forEach((x, i) => { seen2.push(x); if (i === 0) b.push(6); if (x === 3) b.splice(3, 1); });
console.log(seen2.join(), b.join());
const c = [1, 2, 3];
const mapped = c.map((x, i) => { if (i === 0) c.push(4); if (i === 1) c.pop(); return x * 10; });
console.log(mapped.join(), c.join(), mapped.length);
const d = [5, 6, 7, 8];
const seen3: string[] = [];
for (let i = 0; i < d.length; i++) { seen3.push(`${i}:${d[i]}`); if (d[i] === 6) d.splice(i, 1); }
console.log(seen3.join(' '), d.join());
const e = [1, 2, 3];
let n = 0;
for (const x of e) { if (n++ < 3) e.push(x * 10); }
console.log(e.join(), n);
const f = [3, 1, 2];
const filtered = f.filter((x, i, arr) => { if (i === 0) arr[2] = 100; return x > 1; });
console.log(filtered.join(), f.join());
const g = [1, 2, 3, 4];
const iter = g.entries();
g.length = 2;
console.log(JSON.stringify([...iter]));
const h = [1, 2, 3];
const vals = h.values();
h.push(4);
console.log([...vals].join());
const red = [1, 2, 3].reduce((s, x, i, arr) => { if (i === 0) arr.push(10); return s + x; }, 0);
console.log(red);
