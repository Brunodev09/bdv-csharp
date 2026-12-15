// generator function expressions, generator methods in object literals, array iterators by hand, re-entrancy
const g = (s: string, n: number) => (function* () { for (let i = 0; i < n; i++) yield s + i; })();
console.log([...g('a', 3)].join());
const obj = { *range(start = 0, end = 3) { for (let i = start; i < end; i++) yield i; } };
console.log([...obj.range()].join(), [...obj.range(5, 7)].join());
const arr = ['a', 'b', 'c'];
const it = arr[Symbol.iterator]();
console.log(JSON.stringify(it.next()), JSON.stringify([...it]));
class Countdown { constructor(private n: number) {} *[Symbol.iterator]() { while (this.n > 0) yield this.n--; } }
console.log([...new Countdown(3)].join());

// generators with default/rest parameters, generator functions as object methods, arrow wrappers returning generators
const obj2 = {
  *range(start = 0, end = 3, ...extra: number[]) { for (let i = start; i < end; i++) yield i; yield* extra; },
  *[`keys`]() { yield* Object.keys(this).sort(); },
};
console.log([...obj2.range()].join(), [...obj2.range(5, 7, 100, 200)].join(), [...obj2.range(undefined, 2)].join(), [...obj2.keys()].join());
const lazyMap = <T, U>(it: Iterable<T>, f: (t: T, i: number) => U) => (function* () { let i = 0; for (const x of it) yield f(x, i++); })();
console.log([...lazyMap('abc', (c, i) => c.repeat(i + 1))].join('|'), [...lazyMap(new Set([1, 2]), x => x * 10)].join());
function* fromEntries<K extends string, V>(o: Record<K, V>) { for (const k of Object.keys(o) as K[]) yield [k, o[k]] as const; }
for (const [k, v] of fromEntries({ hp: 3, mp: 7 })) console.log(k, v);
function* repeatEach<T>(xs: T[], n: number): Generator<T, number, undefined> { let count = 0; for (const x of xs) for (let i = 0; i < n; i++) { yield x; count++; } return count; }
const gg = repeatEach(['x', 'y'], 2);
const seen: string[] = [];
let r = gg.next();
while (!r.done) { seen.push(r.value); r = gg.next(); }
console.log(seen.join(''), r.value);

// a generator re-entering itself is a TypeError; generator values stored in fields and passed around
const self: { it?: Generator<number, void, void> } = {};
self.it = (function* () { yield 1; try { self.it!.next(); } catch (e) { yield e instanceof TypeError ? 2 : -1; } })();
console.log([...self.it].join());
const makers: (() => Iterator<string>)[] = [function* () { yield 'm1'; }, function* () { yield 'm2'; yield 'm3'; }];
console.log(makers.map(m => { const out: string[] = []; const i = m(); for (let r = i.next(); !r.done; r = i.next()) out.push(r.value); return out.join('+'); }).join(' '));
const echo = function* (prefix: string): Generator<string, void, string> { let got = yield `${prefix}?`; while (got !== 'bye') got = yield `${prefix}:${got}`; };
const e = echo('>');
console.log(e.next('ignored').value, e.next('hi').value, e.next('there').value, JSON.stringify(e.next('bye')));
