// binary search variants (lower/upper bound), insertion into sorted arrays, bisect on floats
const lower = (a: number[], x: number) => { let lo = 0, hi = a.length; while (lo < hi) { const m = (lo + hi) >>> 1; if (a[m] < x) lo = m + 1; else hi = m; } return lo; };
const upper = (a: number[], x: number) => { let lo = 0, hi = a.length; while (lo < hi) { const m = (lo + hi) >> 1; if (a[m] <= x) lo = m + 1; else hi = m; } return lo; };
const a = [1, 2, 2, 2, 5, 7, 7, 10, 15];
for (const x of [0, 1, 2, 3, 7, 10, 15, 16, 2.5]) console.log(x, lower(a, x), upper(a, x), upper(a, x) - lower(a, x));
const sorted: number[] = [];
for (const v of [5, 1, 9, 3, 3, 7, 0, 8, 2, 6, 4]) sorted.splice(lower(sorted, v), 0, v);
console.log(sorted.join());
const sqrtBisect = (n: number) => { let lo = 0, hi = Math.max(1, n); for (let i = 0; i < 60; i++) { const m = (lo + hi) / 2; if (m * m < n) lo = m; else hi = m; } return lo; };
console.log(sqrtBisect(2), sqrtBisect(9), sqrtBisect(0.25), sqrtBisect(1e10).toFixed(6));
const cum = [0.1, 0.3, 0.6, 1.0];
const pick = (r: number) => lower(cum, r);
console.log([0, 0.05, 0.1, 0.11, 0.3, 0.5999, 0.6, 0.99, 1].map(pick).join());
const words = ['apple', 'banana', 'cherry', 'date', 'fig', 'grape'];
const findWord = (w: string) => { let lo = 0, hi = words.length - 1; while (lo <= hi) { const m = (lo + hi) >> 1; if (words[m] === w) return m; if (words[m] < w) lo = m + 1; else hi = m - 1; } return -(lo + 1); };
console.log(['apple', 'cherry', 'grape', 'aaa', 'coconut', 'zzz'].map(findWord).join());
