// do-while, for with comma expressions, while with complex conditions, for-in on arrays/objects, loop var scoping
let i = 10;
do { i++; } while (i < 5);
console.log(i);
let n = 0;
do n += 2; while (n < 7);
console.log(n);
const r: string[] = [];
for (let a = 0, b = 10; a < b; a += 3, b -= 2) r.push(`${a}-${b}`);
console.log(r.join(' '));
let x = 0, y = 100;
for (; x < y;) { x += 15; y -= 5; }
console.log(x, y);
let k = 0;
for (;;) { if (++k > 5) break; }
console.log(k);
const arr = ['a', 'b', 'c'];
const idx: string[] = [];
for (const key in arr) idx.push(key + typeof key);
console.log(idx.join());
const obj = { z: 1, a: 2, 5: 3 };
const ks: string[] = [];
for (const key in obj) ks.push(key);
console.log(ks.join());
let s = 0;
for (let q = 0; q < 10; q++) { if (q % 2) continue; if (q > 7) break; s += q; }
console.log(s);
let w = 0, iters = 0;
while (w < 100 && iters < 50) { w = w * 2 + 1; iters++; }
console.log(w, iters);
let total = 0;
for (let a = 1; a <= 3; a++) for (let b = a; b <= 3; b++) total += a * b;
console.log(total);
const fns: (() => number)[] = [];
for (let q = 0; q < 3; q++) { let inner = q * 10; fns.push(() => inner++); }
console.log(fns.map(f => f()).join(), fns.map(f => f()).join());
let v = 5;
while (v --> 0) r.push(String(v));
console.log(r.slice(-5).join(''), v);
