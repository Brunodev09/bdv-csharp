// closures capturing loop variables: let per-iteration, var-like shared, modification inside body
const fs1: (() => number)[] = [];
for (let i = 0; i < 4; i++) fs1.push(() => i);
console.log(fs1.map(f => f()).join());
const fs2: (() => number)[] = [];
for (let i = 0; i < 6; i++) { fs2.push(() => i); i++; }
console.log(fs2.map(f => f()).join());
const fs3: (() => number)[] = [];
for (let i = 0; i < 3; i++) { fs3.push(() => i++); }
console.log(fs3.map(f => f()).join(), fs3.map(f => f()).join());
const fs4: (() => number)[] = [];
let j = 0;
while (j < 3) { fs4.push(() => j); j++; }
console.log(fs4.map(f => f()).join());
const fs5: (() => number)[] = [];
let k = 0;
while (k < 3) { const kk = k; fs5.push(() => kk); k++; }
console.log(fs5.map(f => f()).join());
const fs6: (() => string)[] = [];
for (const s of ['a', 'b', 'c']) fs6.push(() => s);
console.log(fs6.map(f => f()).join());
const fs7: (() => string)[] = [];
for (const key in { x: 1, y: 2 }) fs7.push(() => key);
console.log(fs7.map(f => f()).join());
const fs8: (() => number)[] = [];
for (let i = 0, n = 10; i < 3; i++, n--) fs8.push(() => i * 100 + n);
console.log(fs8.map(f => f()).join());
const getters: (() => number)[] = [], setters: ((v: number) => void)[] = [];
for (let i = 0; i < 3; i++) { getters.push(() => i); setters.push(v => { i = v; }); }
setters[1](42);
console.log(getters.map(g => g()).join());
let shared = 0;
const incs = [1, 2, 3].map(n => () => (shared += n));
incs.forEach(f => f()); incs[2]();
console.log(shared);
const fs9: (() => number)[] = [];
let m = 0;
do { const local = m * m; fs9.push(() => local + m); m++; } while (m < 3);
console.log(fs9.map(f => f()).join());
