// generic functions: identity, explicit/inferred type args, constraints, keyof
function identity<T>(x: T): T { return x; }
function first<T>(xs: T[]): T | undefined { return xs[0]; }
function last<T>(xs: readonly T[], fallback: T): T { return xs.length ? xs[xs.length - 1] : fallback; }
console.log(identity(5), identity<string>('s'), identity([1, 2]).length, first([9, 8]), first<number>([]), last([], 'fb'), last(['a', 'b'], 'fb'));
function byId<T extends { id: number }>(items: T[], id: number): T | undefined { return items.find(i => i.id === id); }
const users = [{ id: 1, name: 'ann' }, { id: 2, name: 'bob' }];
console.log(byId(users, 2)?.name, byId(users, 3)?.name ?? 'missing', byId([{ id: 7, hp: 3 }], 7)?.hp);
function pluck<T, K extends keyof T>(xs: T[], k: K): T[K][] { return xs.map(x => x[k]); }
console.log(pluck(users, 'name').join(), pluck(users, 'id').reduce((a, b) => a + b, 0));
function maxBy<T>(xs: T[], f: (x: T) => number): T | undefined { let best: T | undefined, bv = -Infinity; for (const x of xs) { const v = f(x); if (v > bv) { bv = v; best = x; } } return best; }
console.log(maxBy(['aa', 'b', 'cccc', 'dd'], s => s.length), maxBy([] as number[], x => x), maxBy([3, -9, 4], Math.abs));
function swap<A, B>([a, b]: [A, B]): [B, A] { return [b, a]; }
const sw = swap([1, 'one']);
console.log(sw[0].toUpperCase(), sw[1] + 1, JSON.stringify(swap(swap([true, null]))));
function merge<A extends object, B extends object>(a: A, b: B): A & B { return { ...a, ...b }; }
const m = merge({ x: 1 }, { y: 'two' });
console.log(m.x, m.y, JSON.stringify(m));
function count<T>(xs: Iterable<T>): number { let n = 0; for (const _ of xs) n++; return n; }
console.log(count([1, 2, 3]), count('héllo'), count(new Set([1, 1, 2])), count(new Map([[1, 2]])));
function defaulted<T = string>(x?: T): T[] { return x === undefined ? [] : [x]; }
console.log(defaulted().length, defaulted(3)[0], defaulted<number | null>(null).length);
const wrap = <T,>(v: T) => ({ v, get: () => v });
console.log(wrap(10).get() + 1, wrap('x').get().repeat(3));
