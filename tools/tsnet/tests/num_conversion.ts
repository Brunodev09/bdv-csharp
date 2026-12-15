// Number() / unary + / implicit conversions
const strs: string[] = ['42', '', '  ', ' 12 ', '12px', '0x10', '0b11', '0o7', '1e3', '-1e-3', '.5', '5.', '+5', '--5', 'Infinity', '-Infinity', 'infinity', 'NaN', '1,000', '1 000', '\n\t42\n', '0.0000001', '00', '-0', '1e1000'];
for (const s of strs) console.log(JSON.stringify(s), Number(s), +s, Object.is(Number(s), -0));
console.log(Number(true), Number(false), Number(null), Number(undefined), Number([]), Number([5]), Number([1, 2]), Number({}), Number('3') + 1);
const s3: any = '3', s10: any = '10', t: any = true, nl: any = null;
console.log('3' + 4, 3 + '4', s3 - 4, s3 * 4, s10 / 4, s10 % 4, t + 1, nl + 1, s3 + 1, s3 + t);
console.log(Number.isInteger(5), Number.isInteger(5.0), Number.isInteger(5.5), Number.isInteger(NaN), Number.isInteger(1e300), Number.isInteger(-0));
console.log(Number.isFinite(1), Number.isFinite(Infinity), Number.isFinite(NaN), isFinite(Number('5')), Number.isNaN(NaN), Number.isNaN(0 / 0), isNaN(Number('abc')));
console.log(Number.isSafeInteger(2 ** 53 - 1), Number.isSafeInteger(2 ** 53), Number.isSafeInteger(1.5), Number.isSafeInteger(-(2 ** 53 - 1)));
console.log((25).valueOf(), Number(25).toString(), typeof Number('5'), Number('5').toFixed(1));
