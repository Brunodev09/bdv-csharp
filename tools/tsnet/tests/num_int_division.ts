// integer division idioms: Math.floor vs Math.trunc vs |0 vs ~~ on negatives and large values, divmod
const pairs: [number, number][] = [[7, 2], [-7, 2], [7, -2], [-7, -2], [1, 3], [-1, 3], [0, 5], [5, 5], [2 ** 31, 2], [2 ** 32 + 3, 2], [1e10, 7], [-1e10, 7], [9007199254740991, 2]];
for (const [a, b] of pairs) {
  const q = a / b;
  console.log(a, b, Math.floor(q), Math.trunc(q), q | 0, ~~q, Math.round(q), a % b, ((a % b) + b) % b, a - Math.floor(q) * b);
}
const divmod = (a: number, b: number) => [Math.floor(a / b), a - Math.floor(a / b) * b];
console.log(JSON.stringify([divmod(17, 5), divmod(-17, 5), divmod(17, -5), divmod(0.5, 0.1), divmod(-0.5, 0.25)]));
const toHMS = (s: number) => [Math.floor(s / 3600), Math.floor((s % 3600) / 60), s % 60].map(v => String(v).padStart(2, '0')).join(':');
console.log([0, 59, 60, 3599, 3600, 86399, 90061, 359999].map(toHMS).join(' '));
const digits = (n: number) => { const d: number[] = []; do { d.unshift(n % 10); n = Math.floor(n / 10); } while (n > 0); return d; };
console.log(digits(0).join(), digits(9).join(), digits(1234567890).join(''), digits(2 ** 53).join(''));
