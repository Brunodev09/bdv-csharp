// numeric literal forms and Number constants
console.log(0x10, 0X1F, 0o17, 0O7, 0b101, 0B11, 1_000_000, 1e3, 1E-3, .5, 5., 0.0, 1_0.0_1, 0xFFFF_FFFF, 2e308, 1e-400);
console.log(Number.MAX_SAFE_INTEGER, Number.MIN_SAFE_INTEGER, Number.MAX_VALUE, Number.MIN_VALUE, Number.EPSILON, Number.POSITIVE_INFINITY, Number.NEGATIVE_INFINITY, Number.NaN);
console.log(0.1, 0.12345678901234567890, 123456789012345678, 1.0, 100.50, 1e0, 9.99e-5, 1.23456789e-7, 12e20, 12e21);
const arr = [1, 2.0, 3.50, -4e2, 0xff];
console.log(arr.join(), arr.map(x => typeof x).join());
console.log((5).toString().length, 5..toString(), 5 .toFixed(1), (-5).toString(), -5 .toString());
