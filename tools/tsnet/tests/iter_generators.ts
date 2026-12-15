// generators: yield in loops, return values, manual next(), next(arg) two-way communication
function* count(from: number, to: number, step = 1) { for (let i = from; step > 0 ? i <= to : i >= to; i += step) yield i; return 'done'; }
console.log([...count(1, 5)].join(), [...count(10, 0, -3)].join(), [...count(5, 1)].length);
const g = count(1, 2);
console.log(JSON.stringify(g.next()), JSON.stringify(g.next()), JSON.stringify(g.next()), JSON.stringify(g.next()));
function* fib() { let [a, b] = [0, 1]; for (;;) { yield a; [a, b] = [b, a + b]; } }
const first15: number[] = [];
for (const f of fib()) { if (first15.length >= 15) break; first15.push(f); }
console.log(first15.join());
function* take<T>(it: Iterable<T>, n: number) { if (n <= 0) return; for (const x of it) { yield x; if (--n <= 0) return; } }
function* map<T, U>(it: Iterable<T>, f: (t: T) => U) { for (const x of it) yield f(x); }
function* filter<T>(it: Iterable<T>, p: (t: T) => boolean) { for (const x of it) if (p(x)) yield x; }
console.log([...take(map(filter(fib(), x => x % 2 === 0), x => x * 10), 6)].join(), [...take(fib(), 0)].length);
const log: string[] = [];
function* traced() { log.push('start'); yield 1; log.push('after1'); yield 2; log.push('end'); }
const t = traced();
log.push('created');
t.next(); log.push('got1'); t.next(); t.next();
console.log(log.join(' '));
function* withReturn() { yield 'a'; return 'r'; }
console.log([...withReturn()].join(), Array.from(withReturn()).length);
