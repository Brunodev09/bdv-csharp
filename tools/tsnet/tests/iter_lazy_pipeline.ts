// lazy iterator pipelines over infinite generators (game-like spawn schedules)
function* naturals() { let n = 1; while (true) yield n++; }
function* lcg(seed: number) { let s = seed; while (true) { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; yield s / 4294967296; } }
function* zip<A, B>(a: Iterable<A>, b: Iterable<B>): Generator<[A, B]> { const ib = b[Symbol.iterator](); for (const x of a) { const y = ib.next(); if (y.done) return; yield [x, y.value]; } }
function* takeWhile<T>(it: Iterable<T>, p: (t: T) => boolean) { for (const x of it) { if (!p(x)) return; yield x; } }
function* scan<T, A>(it: Iterable<T>, f: (a: A, t: T) => A, init: A) { let a = init; for (const x of it) { a = f(a, x); yield a; } }
function* chunk<T>(it: Iterable<T>, n: number) { let buf: T[] = []; for (const x of it) { buf.push(x); if (buf.length === n) { yield buf; buf = []; } } if (buf.length) yield buf; }
const spawns = takeWhile(scan(zip(naturals(), lcg(42)), (t, [i, r]) => t + 1 + Math.floor(r * 5), 0), t => t < 60);
console.log([...spawns].join());
console.log([...chunk(takeWhile(naturals(), n => n <= 10), 3)].map(c => c.join('')).join('|'));
let pulled = 0;
function* counted() { for (const n of naturals()) { pulled++; yield n; } }
const firstSquareOver50 = (() => { for (const n of counted()) if (n * n > 50) return n; })();
console.log(firstSquareOver50, pulled);
const rnd = lcg(7);
const picks: string[] = [];
for (const [i, r] of zip(naturals(), rnd)) { if (i > 8) break; picks.push(['orc', 'elf', 'imp'][Math.floor(r * 3)]); }
console.log(picks.join());
