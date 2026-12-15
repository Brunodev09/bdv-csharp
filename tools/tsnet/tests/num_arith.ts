// NaN / Infinity arithmetic, % with negatives, division
const pairs: [number, number][] = [[7, 3], [-7, 3], [7, -3], [-7, -3], [5.5, 2], [-5.5, 2], [0, 5], [-0, 5], [5, 0], [-5, 0], [0, 0],
  [Infinity, 2], [2, Infinity], [-2, Infinity], [Infinity, Infinity], [NaN, 1], [1e308, 1e-308], [0.3, 0.1], [10, 0.1], [-1, 1], [2 ** 53, 3]];
for (const [a, b] of pairs) {
  console.log(a, b, '|', a + b, a - b, a * b, a / b, a % b, Object.is(a % b, -0), Math.floor(a / b));
}
console.log(Infinity - Infinity, Infinity * 0, -Infinity * -1, Infinity / -0, 0 * -Infinity, NaN ** 0, 1 ** NaN);
const nan = 0 / 0;
console.log(nan === nan, nan !== nan, nan < 1, nan >= 1, nan == nan, Object.is(nan, NaN));
console.log(1e308 + 1e308, -1e308 * 10, 5e-324 / 2, 5e-324 * 0.5, -5e-324 / 2, 1 / 3 * 3, 0.1 * 0.1);
const mod = (n: number, m: number) => ((n % m) + m) % m;
console.log(mod(-1, 5), mod(-6, 5), mod(13, 5), mod(-0, 5), mod(-13.5, 5));
let x = 10;
x %= 3; console.log(x); x **= 3; console.log(x); x /= 0; console.log(x); x -= x; console.log(x);
let n = 0.1; n += 0.2; n *= 10; console.log(n, n === 3);
console.log(-(-0), -(0), +(-0), - -1, +'', +' 1 ', +'1,5');
