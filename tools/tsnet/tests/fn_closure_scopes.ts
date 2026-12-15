// closures over block scopes, shadowing, closures created in switch/try/catch/finally blocks, catch param capture
const fs: (() => string)[] = [];
let x = 'outer';
{ let x = 'block1'; fs.push(() => x); { const x = 'block2'; fs.push(() => x); } x = 'block1-mod'; }
fs.push(() => x);
x = 'outer-mod';
try { throw new Error('caught-msg'); } catch (e) { fs.push(() => (e as Error).message); } finally { const f = 'fin'; fs.push(() => f); }
for (const s of ['p', 'q']) { switch (s) { case 'p': { const v = s + '!'; fs.push(() => v); break; } default: fs.push(() => s + '?'); } }
console.log(fs.map(f => f()).join(' '));
function shadow(a: number) { const r: number[] = []; { const a = 10; r.push(a); } r.push(a); const inner = (a: number) => a * 2; r.push(inner(a + 1)); return r.join(); }
console.log(shadow(1));
const makers = { a: () => { let n = 0; return () => ++n; }, b: () => { let n = 100; return () => (n -= 10); } };
const ca = makers.a(), cb = makers.b(), ca2 = makers.a();
console.log(ca(), ca(), cb(), ca2(), cb(), ca());
let late = 'before';
const reader = () => late;
late = 'after';
console.log(reader());
