// == vs === across types (loose equality coercions), Object.is, comparisons between mixed types
const pairs: [unknown, unknown][] = [[0, ''], [0, '0'], ['', '0'], [false, 'false'], [false, '0'], [null, 0], [null, false], [undefined, null], [NaN, NaN], [[], ''], [[1], 1], [[1, 2], '1,2'], [true, 1], [true, '1'], ['1', 1], [0, -0], [{}, '[object Object]'], [Infinity, 'Infinity']];
for (const [a, b] of pairs) {
  const la = a as any, lb = b as any;
  console.log(JSON.stringify(a) ?? String(a), JSON.stringify(b) ?? String(b), la == lb, a === b, Object.is(a, b));
}
const x: any = '10', y: any = 9, z: any = 'abc';
console.log(x > y, x < y, z > y, z < y, '10' < '9', 10 < 9, x >= '10', null as any >= 0, undefined as any >= 0, x == 10.0);
