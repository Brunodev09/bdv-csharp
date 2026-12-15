// Math functions on assorted inputs
const ins: number[] = [0, -0, 1, -1, 0.5, 2, 10, 100, Math.PI, -Math.PI / 2, 1e-10, 1e10, NaN, Infinity, -Infinity];
const f6 = (x: number) => (Number.isFinite(x) ? Number(x.toPrecision(12)) : x);
for (const x of ins) {
  console.log(String(x), [Math.sqrt(x), Math.cbrt(x), Math.abs(x), Math.exp(x), Math.log(x), Math.log2(x), Math.log10(x), Math.log1p(x), Math.expm1(x)].map(f6).join(' '));
  console.log('  trig', [Math.sin(x), Math.cos(x), Math.tan(x), Math.asin(x), Math.acos(x), Math.atan(x), Math.sinh(x), Math.cosh(x), Math.tanh(x), Math.asinh(x), Math.acosh(x), Math.atanh(x)].map(f6).join(' '));
}
console.log(Math.atan2(0, 0), Math.atan2(-0, 0), Math.atan2(0, -0), Math.atan2(1, 0), Math.atan2(-1, -1), Math.atan2(Infinity, Infinity));
console.log(Math.pow(2, 10), Math.pow(-2, 3), Math.pow(0, 0), Math.pow(NaN, 0), Math.pow(1, Infinity), Math.pow(-8, 1 / 3), Math.pow(2, -1074), Math.pow(10, 308) * 10);
console.log(2 ** -1, (-2) ** 2, 0 ** -1, (-0) ** -1, 4 ** 0.5, Infinity ** 0, 10 ** 21, 10 ** -7);
console.log(Math.hypot(), Math.hypot(3, 4), Math.hypot(3, 4, 12), Math.hypot(-3), Math.hypot(NaN, Infinity), Math.hypot(1e200, 1e200));
console.log(Math.clz32(0), Math.clz32(1), Math.clz32(-1), Math.clz32(0x80000000), Math.clz32(2 ** 32 + 1), Math.clz32(0.5));
console.log(Math.imul(3, 4), Math.imul(-5, 12), Math.imul(0xffffffff, 5), Math.imul(0x7fffffff, 0x7fffffff), Math.imul(2 ** 32 + 3, 2));
console.log(Math.E, Math.LN2, Math.LN10, Math.LOG2E, Math.LOG10E, Math.PI, Math.SQRT1_2, Math.SQRT2);
console.log(Math.sqrt(2) * Math.sqrt(2), Math.sin(Math.PI), Math.cos(Math.PI / 2), Math.exp(Math.log(10)), Math.log(Math.E));
