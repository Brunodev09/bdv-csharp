// yield* delegation to generators/arrays/strings/Sets, return value of yield*, recursive generators
function* inner() { yield 'i1'; yield 'i2'; return 'inner-result'; }
function* outer() { yield 'o1'; yield* inner(); yield* [10, 20]; yield* 'hi'; yield* new Set(['s1', 's2']); yield* new Map([['k', 1]]).keys(); }
console.log([...outer()].join(' '));
interface Tree { v: number; kids?: Tree[] }
function* walk(t: Tree, depth = 0): Generator<string> { yield `${'.'.repeat(depth)}${t.v}`; for (const k of t.kids ?? []) yield* walk(k, depth + 1); }
const tree: Tree = { v: 1, kids: [{ v: 2, kids: [{ v: 3 }, { v: 4 }] }, { v: 5 }, { v: 6, kids: [{ v: 7, kids: [{ v: 8 }] }] }] };
console.log([...walk(tree)].join(' '));
function* flatten(a: unknown[]): Generator<unknown> { for (const x of a) if (Array.isArray(x)) yield* flatten(x); else yield x; }
console.log([...flatten([1, [2, [3, [4]], 5], [[6]]])].join());
function* perms(xs: number[]): Generator<number[]> { if (xs.length <= 1) { yield xs; return; } for (let i = 0; i < xs.length; i++) for (const p of perms([...xs.slice(0, i), ...xs.slice(i + 1)])) yield [xs[i], ...p]; }
console.log([...perms([1, 2, 3])].map(p => p.join('')).join(' '));
function* chain<T>(...its: Iterable<T>[]) { for (const it of its) yield* it; }
function* four() { yield 4; }
console.log([...chain([1, 2], new Set([3]), four())].join());
function* range(n: number) { for (let i = 0; i < n; i++) yield i; }
function* pairs(n: number) { for (const i of range(n)) for (const j of range(i)) yield [j, i] as const; }
console.log([...pairs(4)].map(([a, b]) => `${a}${b}`).join(' '));
