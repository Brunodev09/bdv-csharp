// reduce / reduceRight with and without initial value
const a = [1, 2, 3, 4, 5];
console.log(a.reduce((s, x) => s + x), a.reduce((s, x) => s + x, 10), a.reduceRight((s, x) => s + '-' + x, ''), a.reduceRight((s, x) => s * x));
const log: string[] = [];
a.reduce((acc, x, i, arr) => { log.push(`${acc}+${x}@${i}/${arr.length}`); return acc + x; });
console.log(log.join(' '));
log.length = 0;
a.reduceRight((acc, x, i) => { log.push(`${acc}|${x}@${i}`); return acc + x; }, 0);
console.log(log.join(' '));
console.log([7].reduce((s, x) => s + x), [].reduce((s: number, x: number) => s + x, 42), ['a', 'b', 'c'].reduce((s, x) => x + s));
try { ([] as number[]).reduce((s, x) => s + x); } catch (e) { console.log((e as Error).name, (e as Error).message); }
const grouped = ['apple', 'avocado', 'banana', 'blueberry', 'cherry'].reduce<Record<string, string[]>>((g, w) => { (g[w[0]] ??= []).push(w); return g; }, {});
console.log(JSON.stringify(grouped));
const max = [3, 9, 2, 9, 1].reduce((m, x, i, arr) => (x > arr[m] ? i : m), 0);
console.log(max, [[1, 2], [3], [], [4, 5, 6]].reduce((acc, x) => acc.concat(x), [] as number[]).join());
const stats = [4, 8, 15, 16, 23, 42].reduce((s, x) => ({ n: s.n + 1, sum: s.sum + x, min: Math.min(s.min, x), max: Math.max(s.max, x) }), { n: 0, sum: 0, min: Infinity, max: -Infinity });
console.log(JSON.stringify(stats), stats.sum / stats.n);
console.log([0.1, 0.2, 0.3].reduce((a, b) => a + b), [0.1, 0.2, 0.3].reduceRight((a, b) => a + b), [1, 2, 3].reduce((a, b) => a - b), [1, 2, 3].reduceRight((a, b) => a - b));
