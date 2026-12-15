// functions with properties (callable interfaces, Object.assign onto functions), variadic generic wrappers
interface Callable { (x: number): string; desc: string }
const c = ((x: number) => 'v' + x) as Callable;
c.desc = 'callable';
console.log(c(1), c.desc);
function memoizeBy<A extends unknown[], R>(f: (...a: A) => R, key: (...a: A) => string) { const m = new Map<string, R>(); let hits = 0; const g = (...a: A) => { const k = key(...a); if (m.has(k)) { hits++; return m.get(k)!; } const r = f(...a); m.set(k, r); return r; }; return Object.assign(g, { stats: () => `${m.size}/${hits}` }); }
const slowAdd = memoizeBy((a: number, b: number) => a + b, (a, b) => `${a}+${b}`);
console.log(slowAdd(1, 2), slowAdd(1, 2), slowAdd(2, 1), slowAdd.stats());
const counter = Object.assign(() => counter.n++, { n: 0 });
counter(); counter();
console.log(counter.n);
const wrap = <A extends unknown[], R>(f: (...a: A) => R) => (...a: A): R => { const r = f(...a); return r; };
console.log(wrap(Math.max)(3, 9, 4), wrap((s: string, n: number) => s.repeat(n))('ab', 3));
