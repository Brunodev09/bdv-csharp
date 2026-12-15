// number -> string: shortest round-trip and exponent thresholds
const xs: number[] = [
  0, -0, 1, -1, 10, 100, 1e20, 1e21, 1.5e21, 9.999999999999999e20, 123456789012345678901234,
  1e-6, 1e-7, 1.5e-7, 0.000001, 0.0000012345, 0.00000012345, 1.2345e-300, 5e-324, 2.2250738585072014e-308,
  0.1, 0.2, 0.3, 0.1 + 0.2, 0.7 + 0.1, 1 / 3, 2 / 3, 10 / 3, 100 / 7, 1e15 + 0.3, 1e16 + 1, 2 ** 53, 2 ** 64,
  4.35, 0.5, 1.25, 123.456, -987.654321, 3.0000000000000004, 1.7976931348623157e308, 4.9406564584124654e-324,
  25, 1234567.89, 9007199254740991, -9007199254740991, 1e300 * 10, 33.333333333333336, 299792458, 6.02214076e23,
];
for (const x of xs) console.log(String(x) + ' | ' + `${x}` + ' | ' + (x + '') + ' | ' + x.toString());
console.log(String(-0), `${-0}`, -0 + '', [-0].join(), JSON.stringify(-0), (-0).toString());
console.log(String(NaN), String(Infinity), String(-Infinity), `${0 / 0}`, `${1 / 0}`, `${-1 / 0}`);
console.log([1.5, -0, 0, NaN, 1e21, 1e-7].join(';'));
console.log(String(0.1 * 3), String(1.1 * 1.1), String(3 * 1.1), String(0.57 * 100), String(1.15 * 100));
console.log(String(123e-20), String(123e20), String(-1e-7), String(-1e21), String(1e100), String(1.0e-10));
let acc = 0;
for (let i = 0; i < 10; i++) acc += 0.1;
console.log(String(acc), acc === 1, Math.abs(acc - 1) < Number.EPSILON);
console.log(String(Number.MAX_SAFE_INTEGER + 2), String(2 ** 53 + 1), String(2 ** 53 + 2), String(-(2 ** 63)));
console.log(String(0.000001), String(0.0000001), String(0.00001), String(1e-5 * 3));
