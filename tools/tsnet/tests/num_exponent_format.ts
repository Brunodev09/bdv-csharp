// exponent-form outputs from arithmetic: tiny/huge products, String vs toString vs template vs join vs JSON
const vals: number[] = [];
for (let e = -12; e <= 24; e += 3) vals.push(1.2345 * 10 ** e);
console.log(vals.map(String).join(' '));
console.log(vals.map(v => v.toExponential(3)).join(' '));
console.log(JSON.stringify(vals));
const pows = [1e20, 1e21, 1e22, 123e19, 123e18, 1e-6, 1e-7, 0.000001234, 0.0000001234, 2 ** -20, 2 ** 70];
console.log(pows.join(' '), `${pows[1]}`, pows[4] + '');
console.log((1e21).toString(10), (1e-7).toString(10), (123.456e-10).toString());
console.log(Number('1e21'), Number('1E-7'), Number('.1e1'), Number('1e+2'), Number('-1.5e-3'), parseFloat('1e1000'), parseFloat('2e-400'));
