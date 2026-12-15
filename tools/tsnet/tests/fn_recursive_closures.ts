// recursive closures and arrow functions referencing themselves via const, Y-combinator-free memo, trampolines
const fib: (n: number) => number = n => (n < 2 ? n : fib(n - 1) + fib(n - 2));
console.log(fib(22));
const memoFib = (() => { const m: number[] = [0, 1]; const f = (n: number): number => (m[n] ??= f(n - 1) + f(n - 2)); return f; })();
console.log(memoFib(90), memoFib(50));
type Thunk<T> = T | (() => Thunk<T>);
const trampoline = <T,>(t: Thunk<T>): T => { while (typeof t === 'function') t = (t as () => Thunk<T>)(); return t; };
const sumTo = (n: number, acc = 0): Thunk<number> => (n === 0 ? acc : () => sumTo(n - 1, acc + n));
console.log(trampoline(sumTo(100000)));
const walk = (obj: unknown, path: string[] = []): string[] => typeof obj === 'object' && obj !== null ? Object.entries(obj).flatMap(([k, v]) => walk(v, [...path, k])) : [`${path.join('.')}=${String(obj)}`];
console.log(walk({ a: 1, b: { c: [2, 3], d: { e: null } } }).join(' '));
const counter = (() => { let depth = 0, maxDepth = 0; const visit = (n: number): number => { depth++; maxDepth = Math.max(maxDepth, depth); const r = n <= 1 ? 1 : visit(n - 1) + visit(n - 2); depth--; return r; }; return (n: number) => [visit(n), maxDepth]; })();
console.log(counter(15).join(), counter(5).join());
