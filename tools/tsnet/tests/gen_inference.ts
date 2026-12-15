// type argument inference through callbacks, return types, tuples and object literals (runtime behaviour only)
const mapValues = <V, R>(o: Record<string, V>, f: (v: V, k: string) => R): Record<string, R> => Object.fromEntries(Object.entries(o).map(([k, v]) => [k, f(v, k)]));
console.log(JSON.stringify(mapValues({ a: 1, b: 2 }, v => v * 10)), JSON.stringify(mapValues({ x: 'hi' }, (v, k) => k + v.length)));
const tuple = <T extends unknown[]>(...xs: T) => xs;
const t = tuple(1, 'a', true);
console.log(t.length, typeof t[0], typeof t[1], typeof t[2], JSON.stringify(t));
const pipe2 = <A, B, C>(a: A, f: (a: A) => B, g: (b: B) => C) => g(f(a));
console.log(pipe2('3', Number, n => n * 2), pipe2([1, 2], xs => xs.length, n => 'len' + n));
const fromPairs = <K extends string, V>(ps: [K, V][]) => Object.fromEntries(ps) as Record<K, V>;
const fp = fromPairs([['x', 1], ['y', 2]]);
console.log(fp.x + fp.y);
const firstDefined = <T,>(...xs: (T | undefined | null)[]): T | undefined => xs.find((x): x is T => x !== undefined && x !== null);
console.log(firstDefined(undefined, null, 0, 5), firstDefined<string>(null, ''), firstDefined());
const lazy = <T,>(f: () => T) => { let done = false, v!: T; return () => (done ? v : ((done = true), (v = f()))); };
let calls = 0;
const lz = lazy(() => { calls++; return [1, 2, 3]; });
console.log(lz().length, lz() === lz(), calls);
function groupInto<T, K extends PropertyKey>(xs: T[], key: (t: T) => K) { const r = {} as Record<K, T[]>; for (const x of xs) (r[key(x)] ||= []).push(x); return r; }
console.log(JSON.stringify(groupInto([1, 2, 3, 4, 5, 6], n => (n % 3 === 0 ? 'fizz' : n % 2 ? 'odd' : 'even'))));
