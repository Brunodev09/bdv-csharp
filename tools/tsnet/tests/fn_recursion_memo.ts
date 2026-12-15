// memoized recursion with Map caches and string keys: edit distance, knapsack, partition counts, collatz
const editDist = (a: string, b: string): number => { const memo = new Map<string, number>(); const go = (i: number, j: number): number => { if (i === a.length) return b.length - j; if (j === b.length) return a.length - i; const k = i + ',' + j; const c = memo.get(k); if (c !== undefined) return c; const r = a[i] === b[j] ? go(i + 1, j + 1) : 1 + Math.min(go(i + 1, j), go(i, j + 1), go(i + 1, j + 1)); memo.set(k, r); return r; }; return go(0, 0); };
console.log(editDist('kitten', 'sitting'), editDist('', 'abc'), editDist('flaw', 'lawn'), editDist('intention', 'execution'));
const items = [{ w: 12, v: 4 }, { w: 2, v: 2 }, { w: 1, v: 1 }, { w: 1, v: 2 }, { w: 4, v: 10 }];
const knap = (i: number, cap: number, memo = new Map<number, number>()): number => { if (i === items.length) return 0; const key = i * 1000 + cap; if (memo.has(key)) return memo.get(key)!; let best = knap(i + 1, cap, memo); if (items[i].w <= cap) best = Math.max(best, items[i].v + knap(i + 1, cap - items[i].w, memo)); memo.set(key, best); return best; };
console.log(knap(0, 15), knap(0, 5), knap(0, 0));
const pmemo = new Map<string, number>();
const partitions = (n: number, max: number): number => { if (n === 0) return 1; if (n < 0 || max === 0) return 0; const k = `${n}:${max}`; if (!pmemo.has(k)) pmemo.set(k, partitions(n - max, max) + partitions(n, max - 1)); return pmemo.get(k)!; };
console.log([5, 10, 20, 50, 100].map(n => partitions(n, n)).join(), pmemo.size);
const clen = new Map<number, number>([[1, 1]]);
const collatz = (n: number): number => { const c = clen.get(n); if (c) return c; const r = 1 + collatz(n % 2 ? 3 * n + 1 : n / 2); clen.set(n, r); return r; };
let best = 0, arg = 0;
for (let i = 1; i < 10000; i++) { const l = collatz(i); if (l > best) { best = l; arg = i; } }
console.log(arg, best, clen.size);
