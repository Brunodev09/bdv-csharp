// tuples: optional elements, rest elements, readonly, as const, tuple returns and destructuring
type P2 = [number, number];
type Opt = [string, number?];
type Rest = [string, ...number[]];
const p: P2 = [3, 4];
const o1: Opt = ['a'], o2: Opt = ['b', 2];
const r: Rest = ['sum', 1, 2, 3];
console.log(p.length, o1.length, o2.length, o1[1] ?? 'none', (r.slice(1) as number[]).reduce((a, b) => a + b, 0), JSON.stringify([p, o1, o2, r]));
function minmax(xs: number[]): [min: number, max: number] { return [Math.min(...xs), Math.max(...xs)]; }
const [mn, mx] = minmax([5, -2, 9, 0]);
console.log(mn, mx);
const DIRS = [[0, 1], [1, 0], [0, -1], [-1, 0]] as const;
console.log(DIRS.length, DIRS.map(([dx, dy]) => dx * 10 + dy).join());
const CONFIG = { name: 'game', sizes: [1, 2, 3], nested: { deep: true } } as const;
console.log(CONFIG.name, CONFIG.sizes.join('|'), CONFIG.nested.deep, Object.keys(CONFIG).join());
const pairs: [string, number][] = [['b', 2], ['a', 1], ['c', 3]];
pairs.sort((x, y) => x[1] - y[1]);
console.log(pairs.map(([k, v]) => k + v).join(), Object.fromEntries(pairs).a);
const ro: readonly number[] = [3, 1, 2];
console.log(ro.slice().sort().join(), ro.indexOf(2), ro.includes(5));
const swap = <A, B>([a, b]: readonly [A, B]): [B, A] => [b, a];
console.log(JSON.stringify(swap([1, 'x'] as const)));
const entries: Array<[key: string, value: number | null]> = [['x', 1], ['y', null]];
for (const [k, v] of entries) console.log(k, v ?? 'nil');
