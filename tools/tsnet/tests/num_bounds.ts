// boundary values: MAX_SAFE_INTEGER math, MIN_VALUE subnormals, overflow to Infinity, EPSILON comparisons
const M = Number.MAX_SAFE_INTEGER;
console.log(M, M + 1, M + 2, M + 3, M * 2, -M - 2, M / 2, Math.floor(M / 2), M % 10, (M + 1) / 2 ** 53);
console.log(Number.MIN_VALUE, Number.MIN_VALUE / 2, Number.MIN_VALUE * 2, 2.2250738585072014e-308 / 2, 4.9e-324 === Number.MIN_VALUE);
console.log(Number.MAX_VALUE, Number.MAX_VALUE * 2, Number.MAX_VALUE + 1, -Number.MAX_VALUE * 1.5, Number.MAX_VALUE / 0.5);
console.log(1 + Number.EPSILON, 1 + Number.EPSILON / 2, 1 - Number.EPSILON / 2, (1 + Number.EPSILON) - 1 === Number.EPSILON);
const close = (a: number, b: number) => Math.abs(a - b) <= Number.EPSILON * Math.max(1, Math.abs(a), Math.abs(b));
console.log(close(0.1 + 0.2, 0.3), close(1e10 + 1e-6, 1e10), close(100, 100.0000001), close(1, 1 + 2 ** -52));
console.log(2 ** 1023, 2 ** 1024, 2 ** -1074, 2 ** -1075, (2 ** 31) * (2 ** 31), 1e308 * 10, -1e308 * 10);
console.log(Math.round(2 ** 52 + 0.5), Math.round(-(2 ** 52) - 0.5), Math.floor(2 ** 53 - 0.5), Math.ceil(1e-320), Math.trunc(-1e-320));
