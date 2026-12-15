// JSON number handling: computed floats, big integers beyond 2^53, exponent forms, negative zero, parse precision
const computed = { a: 0.1 + 0.2, b: 1 / 3, c: 2 / 3 * 3, d: 1e21 + 1, e: 2 ** 53 + 1, f: -0, g: 1e-7 * 3, h: 100 / 7, i: 1.5e300 * 1e10, j: -1e-320 };
console.log(JSON.stringify(computed));
const texts = ['9007199254740993', '1.0', '1.50', '-0', '1e400', '-1e-400', '0.1e1', '123456789.123456789', '1E21', '5e-324', '2.4703282292062328e-324'];
for (const t of texts) { const v = JSON.parse(t) as number; console.log(t, v, JSON.stringify(v), Object.is(v, -0)); }
const arr = JSON.parse('[0.1, 0.2, 0.3]') as number[];
console.log(arr.reduce((a, b) => a + b, 0), JSON.stringify(arr.map(x => x * 3)));
const big = { id: 12345678901234567890, small: 0.000001, smaller: 0.0000001 };
console.log(JSON.stringify(big), JSON.parse(JSON.stringify(big)).id === big.id);
