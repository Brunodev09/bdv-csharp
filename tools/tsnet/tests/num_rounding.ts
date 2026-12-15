// Math.round/floor/ceil/trunc/sign edge cases
const vals: number[] = [0, -0, 0.5, -0.5, 1.5, -1.5, 2.5, -2.5, 0.49999999999999994, -0.49999999999999994, 0.4, -0.4, 0.6, -0.6,
  1.4999999999999998, 2 ** 52 + 0.5, 4503599627370497, -(2 ** 52) - 0.5, 1e21 + 0.5, 9007199254740991, -9007199254740991,
  3.7, -3.7, 1e-300, -1e-300, NaN, Infinity, -Infinity, 123456.789, -123456.789, 2147483647.5, -2147483648.5, 4294967296.7];
for (const v of vals) {
  console.log(String(v), Math.round(v), Math.floor(v), Math.ceil(v), Math.trunc(v), Math.sign(v), Object.is(Math.round(v), -0), Object.is(Math.ceil(v), -0));
}
const r = (x: number, d: number) => Math.round(x * 10 ** d) / 10 ** d;
console.log(r(1.005, 2), r(2.675, 2), r(-1.005, 2), r(123.4567, 3), r(0.1 + 0.2, 10));
console.log(Math.fround(5.5), Math.fround(5.05), Math.fround(2 ** 128), Math.fround(1e-50), Math.fround(0.1), Math.fround(-0));
console.log(~~3.7, ~~-3.7, 3.7 | 0, -3.7 | 0, Math.floor(-3.7) | 0, (2 ** 32 + 5.5) | 0, ~~(2 ** 31));
