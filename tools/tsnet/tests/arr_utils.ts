// hand-written generic array helpers as found in game code
function chunk<T>(a: T[], n: number): T[][] { const out: T[][] = []; for (let i = 0; i < a.length; i += n) out.push(a.slice(i, i + n)); return out; }
function zip<A, B>(a: A[], b: B[]): [A, B][] { return a.slice(0, Math.min(a.length, b.length)).map((x, i) => [x, b[i]]); }
function groupBy<T, K extends string | number>(a: T[], key: (t: T) => K): Record<K, T[]> {
  const r = {} as Record<K, T[]>;
  for (const x of a) (r[key(x)] ??= []).push(x);
  return r;
}
function uniqBy<T>(a: T[], key: (t: T) => unknown): T[] { const seen = new Set<unknown>(); return a.filter(x => (seen.has(key(x)) ? false : (seen.add(key(x)), true))); }
function range(start: number, end: number, step = 1): number[] { const r: number[] = []; for (let i = start; step > 0 ? i < end : i > end; i += step) r.push(i); return r; }
function partition<T>(a: T[], pred: (t: T) => boolean): [T[], T[]] { const y: T[] = [], n: T[] = []; for (const x of a) (pred(x) ? y : n).push(x); return [y, n]; }
const nums = range(0, 10);
console.log(JSON.stringify(chunk(nums, 3)), JSON.stringify(chunk([], 2)), JSON.stringify(zip(['a', 'b', 'c'], [1, 2])));
console.log(JSON.stringify(groupBy(nums, n => (n % 3 === 0 ? 'fizz' : 'other'))), JSON.stringify(groupBy(['aa', 'b', 'cc', 'ddd'], s => s.length)));
console.log(JSON.stringify(uniqBy([{ t: 1 }, { t: 2 }, { t: 1 }], o => o.t)), JSON.stringify(range(10, 0, -3)), JSON.stringify(range(0, 1, 0.25)));
const [evens, odds] = partition(nums, n => n % 2 === 0);
console.log(evens.join(), odds.join());
const sumBy = <T>(a: T[], f: (t: T) => number) => a.reduce((s, x) => s + f(x), 0);
const maxBy = <T>(a: T[], f: (t: T) => number) => a.reduce<T | undefined>((m, x) => (m === undefined || f(x) > f(m) ? x : m), undefined);
const units = [{ n: 'a', hp: 3 }, { n: 'b', hp: 9 }, { n: 'c', hp: 9 }, { n: 'd', hp: 1 }];
console.log(sumBy(units, u => u.hp), maxBy(units, u => u.hp)?.n, maxBy([], (u: number) => u), JSON.stringify(units.map(u => u.n).sort().reverse()));
const shuffledIdx = (n: number, seed: number) => { const a = range(0, n); let s = seed; for (let i = n - 1; i > 0; i--) { s = (s * 1103515245 + 12345) % 2147483648; const j = s % (i + 1); [a[i], a[j]] = [a[j], a[i]]; } return a; };
console.log(shuffledIdx(10, 1).join(), shuffledIdx(10, 2).join());
