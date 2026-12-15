// round trips: numbers, strings, deep structures; stringify(parse(s)) stability; deep equality via JSON
const nums = [0, -0, 0.1, 1 / 3, 2 ** 53, 2 ** 53 + 2, 1e-7, 1e21, 5e-324, 1.7976931348623157e308, -123.456, 100];
for (const n of nums) { const s = JSON.stringify(n); const back = JSON.parse(s) as number; console.log(s, back === n || (Number.isNaN(back) && Number.isNaN(n)), Object.is(back, n)); }
const strs = ['', 'a"b', 'c\\d', '\u0001', '\n\r\t', '日本', '😀', ' ', 'x'.repeat(5)];
console.log(strs.every(s => JSON.parse(JSON.stringify(s)) === s), JSON.stringify(strs));
const deep = { a: [1, { b: [2, { c: [3, { d: 'end' }] }] }], e: { f: { g: { h: { i: [null, true] } } } } };
const s1 = JSON.stringify(deep);
const s2 = JSON.stringify(JSON.parse(s1));
console.log(s1 === s2, s1.length);
const deepEq = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);
console.log(deepEq({ x: 1, y: [2] }, { x: 1, y: [2] }), deepEq({ x: 1, y: 2 }, { y: 2, x: 1 }), deepEq([1, undefined], [1, null]));
const clone = <T,>(v: T): T => JSON.parse(JSON.stringify(v));
const orig = { list: [{ n: 1 }], when: 'now' };
const c = clone(orig);
c.list[0].n = 99;
console.log(orig.list[0].n, c.list[0].n);
const pretty = JSON.stringify({ k: [1, 2], o: { p: 'q' } }, null, 2);
console.log(pretty.split('\n').length, JSON.stringify(JSON.parse(pretty)));
