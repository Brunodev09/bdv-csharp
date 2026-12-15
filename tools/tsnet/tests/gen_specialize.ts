// the same generic code instantiated with number, string, boolean, object, union, null/undefined
function eqCount<T>(xs: T[], v: T): number { let n = 0; for (const x of xs) if (x === v) n++; return n; }
console.log(eqCount([1, 2, 1, NaN], 1), eqCount([NaN], NaN), eqCount(['a', 'b', 'a'], 'a'), eqCount([true, false, true], true), eqCount([null, undefined, null], null));
const o = { k: 1 };
console.log(eqCount([o, { k: 1 }, o], o), eqCount<number | string>([1, '1', 1], '1'), eqCount([0, -0], -0));
function describe<T>(x: T): string { return `${typeof x}:${String(x)}:${JSON.stringify(x)}`; }
console.log([describe(1.5), describe('s'), describe(true), describe(null), describe(undefined), describe([1]), describe({ a: 1 })].join(' | '));
function uniq<T>(xs: T[]): T[] { return [...new Set(xs)]; }
console.log(JSON.stringify(uniq([3, 1, 3, NaN, NaN, -0, 0])), JSON.stringify(uniq(['x', 'y', 'x'])), uniq([o, o, { k: 1 }]).length);
function sortedCopy<T>(xs: T[], key: (x: T) => number | string): T[] { return xs.slice().sort((a, b) => { const ka = key(a), kb = key(b); return ka < kb ? -1 : ka > kb ? 1 : 0; }); }
console.log(sortedCopy([3, 10, 2], x => x).join(), sortedCopy([3, 10, 2], x => String(x)).join(), sortedCopy(['bb', 'a', 'ccc'], s => -s.length).join());
function getOr<T>(m: Map<string, T>, k: string, d: T): T { return m.has(k) ? m.get(k)! : d; }
const mn = new Map<string, number>([['a', 0]]), ms = new Map<string, string>([['a', '']]), mb = new Map<string, boolean>([['a', false]]);
console.log(getOr(mn, 'a', 9), getOr(mn, 'b', 9), JSON.stringify(getOr(ms, 'a', 'd')), getOr(mb, 'a', true), getOr(mb, 'z', true));
class Box<T> { constructor(public v: T) {} map<U>(f: (v: T) => U) { return new Box(f(this.v)); } isTruthy() { return !!this.v; } }
console.log(new Box(0).isTruthy(), new Box('').isTruthy(), new Box(NaN).isTruthy(), new Box([]).isTruthy(), new Box('0').isTruthy(), new Box(null).isTruthy());
console.log(new Box(2).map(x => x * 1.5).map(String).map(s => s + '!').v, new Box<number | undefined>(undefined).map(x => x ?? 'dflt').v);
function sum<T extends number | string>(xs: T[]): T { return xs.reduce((a, b) => ((a as any) + (b as any)) as T); }
console.log(sum([1, 2, 3]), sum(['a', 'b', 'c']), sum<number | string>([1, '2', 3]));
function zeroOf<T extends number | string | boolean>(sample: T): T { return (typeof sample === 'number' ? 0 : typeof sample === 'string' ? '' : false) as T; }
console.log(JSON.stringify([zeroOf(5), zeroOf('x'), zeroOf(true)]));
