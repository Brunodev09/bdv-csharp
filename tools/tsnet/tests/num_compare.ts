// numeric comparisons, NaN, mixed number/string comparisons, Math.max/min
const nan = 0 / 0;
const vals = [-Infinity, -1, -0, 0, 0.5, 1, Infinity, nan];
for (const a of vals) {
  const row: string[] = [];
  for (const b of vals) row.push((a < b ? '<' : '') + (a > b ? '>' : '') + (a === b ? '=' : '') + (a <= b ? 'L' : '') + (a >= b ? 'G' : '') || '.');
  console.log(String(a).padStart(9), row.join(' '));
}
console.log(Math.max(), Math.min(), Math.max(1, 2, nan), Math.min(-0, 0), Math.max(-0, 0), Math.max(...[3, 9, 2]), Math.min(...[3, 9, 2]), Math.max(...[] as number[]));
console.log(Math.max(1, '5' as unknown as number), Math.min(-Infinity, -1e308), Math.max(Number.MIN_VALUE, 0), Math.max(1e21, 1e20));
const xs = [5, 1, 9, 3, 7, -2, 9, 0];
let lo = Infinity, hi = -Infinity, sum = 0;
for (const x of xs) { lo = Math.min(lo, x); hi = Math.max(hi, x); sum += x; }
console.log(lo, hi, sum, sum / xs.length, xs.reduce((a, b) => Math.max(a, b)), xs.indexOf(Math.max(...xs)));
const clamp = (v: number, a: number, b: number) => Math.min(b, Math.max(a, v));
console.log(clamp(5, 0, 10), clamp(-5, 0, 10), clamp(15, 0, 10), clamp(nan, 0, 10), clamp(-0, 0, 10), clamp(0.5, 1, 0));
const lerp = (a: number, b: number, t: number) => a + (b - a) * t;
console.log(lerp(0, 10, 0.5), lerp(0, 10, 0.1), lerp(1, 2, 1 / 3), lerp(-5, 5, 0.75), lerp(0, 1, 1.5), lerp(1e10, 1e10 + 1, 0.5));
console.log(1 == 1.0, 0.1 + 0.2 == 0.3, 0.1 + 0.2 > 0.3, Math.abs(0.3 - (0.1 + 0.2)) < Number.EPSILON, 2 ** 53 == 2 ** 53 + 1);
