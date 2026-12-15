// parseInt / parseFloat
const ints: string[] = ['42', '  42  ', '-42', '+42', '42.9', '42px', 'px42', '', ' ', '0x1A', '0X1a', '-0x10', '0b101', '0o17', '017', '1e3', '9007199254740993', '123456789012345678901234567890', 'Infinity', 'NaN', '\t\n 7', '٣', '-0', '00012', '1_000'];
for (const s of ints) console.log(JSON.stringify(s), parseInt(s), parseFloat(s), Number(s));
console.log(parseInt('ff', 16), parseInt('FF', 16), parseInt('z', 36), parseInt('Z', 36), parseInt('10', 36), parseInt('101', 2), parseInt('102', 2), parseInt('2', 2));
console.log(parseInt('0x10', 16), parseInt('0x10', 10), parseInt('10', 0), parseInt('10', 1), parseInt('10', 37), parseInt('777', 8), parseInt('-777', 8));
console.log(parseFloat('3.14abc'), parseFloat('.5'), parseFloat('-.5e2'), parseFloat('1e'), parseFloat('1e+'), parseFloat('1e+2'), parseFloat('1.2.3'), parseFloat('Infinityx'), parseFloat('-Infinity'), parseFloat('infinity'));
console.log(parseFloat('0.1e-6'), parseFloat('1E400'), parseFloat('-1e-400'), parseFloat('  \n12.50  '), parseFloat('5e-324'), parseFloat('.'), parseFloat('-'), parseFloat('+.1'));
console.log(typeof Number.parseInt, typeof Number.parseFloat, Number.parseInt('12abc'), Number.parseFloat('1.5e1x'));   // (function identity across aliases is not preserved)
console.log(parseInt(String(0.0000005)), parseInt(String(1e21)), Math.trunc(0.0000005));
