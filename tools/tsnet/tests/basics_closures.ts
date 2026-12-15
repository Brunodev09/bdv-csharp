const fns: (() => number)[] = [];
for (let i = 0; i < 3; i++) fns.push(() => i);
console.log(fns.map(f => f()));
const fns2: (() => number)[] = [];
for (let i = 0; i < 3; i++) { fns2.push(() => i); i += 0; }
console.log(fns2.map(f => f()));
function counter() { let n = 0; return { inc: () => ++n, get: () => n }; }
const c1 = counter(), c2 = counter();
c1.inc(); c1.inc(); c2.inc();
console.log(c1.get(), c2.get());
function makeAdder(x: number) { return (y: number) => x + y; }
const add5 = makeAdder(5);
console.log(add5(3), makeAdder(-1)(1));
let shared = 1;
const read = () => shared;
shared = 42;
console.log(read());
const fib = (n: number): number => n < 2 ? n : fib(n - 1) + fib(n - 2);
console.log(fib(20));
function outer() {
  const xs: string[] = [];
  function inner(s: string) { xs.push(s); return xs.length; }
  inner('a'); inner('b');
  return xs.join('+') + inner('c');
}
console.log(outer());
function hoisted() { return later(2); function later(n: number) { return n * 10; } }
console.log(hoisted());
const compose = <A, B, C>(f: (b: B) => C, g: (a: A) => B) => (a: A) => f(g(a));
console.log(typeof compose);
function apply(f: (a: number, b: number) => number, x: number, y: number) { return f(x, y); }
console.log(apply((a, b) => a * b, 6, 7), apply(Math.max, 3, 9));
function defaults(a: number, b = a * 2, c?: string) { return `${a} ${b} ${c}`; }
console.log(defaults(1), defaults(1, 5), defaults(1, undefined, 'z'));
function rest(first: string, ...others: number[]) { return first + others.length + others.join('-'); }
console.log(rest('x'), rest('y', 1, 2, 3), rest('z', ...[4, 5]));
