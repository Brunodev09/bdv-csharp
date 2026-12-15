// higher-order functions, currying, composition, callbacks with fewer params
const compose = <T>(...fns: ((x: T) => T)[]) => (x: T) => fns.reduceRight((v, f) => f(v), x);
const pipe = <T>(...fns: ((x: T) => T)[]) => (x: T) => fns.reduce((v, f) => f(v), x);
const inc = (x: number) => x + 1, dbl = (x: number) => x * 2, sq = (x: number) => x * x;
console.log(compose(inc, dbl, sq)(3), pipe(inc, dbl, sq)(3), compose<number>()(7));
const curry3 = (a: number) => (b: number) => (c: number) => a * 100 + b * 10 + c;
console.log(curry3(1)(2)(3), [1, 2, 3].map(curry3(9)(9)).join());
function partial<A, B, R>(f: (a: A, b: B) => R, a: A) { return (b: B) => f(a, b); }
const greet = (g: string, n: string) => `${g}, ${n}!`;
console.log(partial(greet, 'Hi')('Ann'), ['Bo', 'Cy'].map(partial(greet, 'Yo')).join(' '));
const apply = (f: (a: number, b: number, c: number) => number) => f(1, 2, 3);
console.log(apply(() => 0), apply(a => a), apply((a, b) => a + b), apply((a, b, c) => a + b + c));
const callbacks: ((x: number, i: number, arr: number[]) => number)[] = [x => x, (x, i) => i, (_x, _i, arr) => arr.length];
console.log(callbacks.map(cb => [5, 6].map(cb).join('/')).join(' '));
function times(n: number, f: (i: number) => void) { for (let i = 0; i < n; i++) f(i); }
const acc: number[] = [];
times(4, i => acc.push(i * i));
console.log(acc.join());
const debounceLike = (f: (s: string) => void) => { let last = ''; return (s: string) => { if (s !== last) { last = s; f(s); } }; };
const out: string[] = [];
const d = debounceLike(s => out.push(s));
['a', 'a', 'b', 'b', 'a'].forEach(d);
console.log(out.join());
type Op = (a: number, b: number) => number;
const ops: Record<string, Op> = { '+': (a, b) => a + b, '-': (a, b) => a - b, '*': (a, b) => a * b, '/': (a, b) => a / b };
const rpn = (s: string) => { const st: number[] = []; for (const t of s.split(' ')) { if (t in ops) { const b = st.pop()!, a = st.pop()!; st.push(ops[t](a, b)); } else st.push(Number(t)); } return st[0]; };
console.log(rpn('3 4 + 2 *'), rpn('5 1 2 + 4 * + 3 -'), rpn('1 3 /'));
const fns = [Math.floor, Math.ceil, Math.round, Math.abs, Math.sign];
console.log(fns.map(f => f(-2.5)).join());
