// closures as counters / state holders, captured by reference
function makeCounter(start = 0, step = 1) {
  let n = start;
  return { inc: () => (n += step), dec: () => (n -= step), get: () => n, reset() { n = start; } };
}
const c1 = makeCounter(), c2 = makeCounter(10, 5);
c1.inc(); c1.inc(); c2.dec();
console.log(c1.get(), c2.get(), c1.inc(), c2.inc());
c1.reset();
console.log(c1.get());
function once<T>(f: () => T) { let done = false, val: T | undefined; return () => { if (!done) { done = true; val = f(); } return val as T; }; }
let calls = 0;
const init = once(() => ++calls * 100);
console.log(init(), init(), calls);
function memo(f: (n: number) => number) { const cache = new Map<number, number>(); return (n: number) => { if (!cache.has(n)) cache.set(n, f(n)); return cache.get(n)!; }; }
let slow = 0;
const sq = memo(n => { slow++; return n * n; });
console.log(sq(4), sq(4), sq(5), slow);
let x = 1;
const getX = () => x;
x = 2;
console.log(getX());
function outer() { let v = 'a'; const read = () => v; v = 'b'; const r1 = read(); v = 'c'; return [r1, read()]; }
console.log(outer().join());
const adders = Array.from({ length: 3 }, (_, i) => (y: number) => y + i * 10);
console.log(adders.map(f => f(1)).join());
function gen() { let id = 0; return { next: () => ++id, peek: () => id + 1 }; }
const g1 = gen(), g2 = gen();
console.log(g1.next(), g1.next(), g2.next(), g1.peek(), g2.peek());
let total = 0;
function accumulate(arr: number[]) { arr.forEach(v => { total += v; }); return total; }
console.log(accumulate([1, 2]), accumulate([3]), total);
const nestedState = () => { let a = 0; return () => { let b = 0; return () => `${++a}-${++b}`; }; };
const lvl1 = nestedState();
const lvlA = lvl1(), lvlB = lvl1();
console.log(lvlA(), lvlA(), lvlB(), lvlA());
