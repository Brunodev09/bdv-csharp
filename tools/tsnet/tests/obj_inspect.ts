// console.log of plain objects / nested structures (Node util.inspect formatting)
console.log({});
console.log({ a: 1, b: 'two', c: true, d: null, e: undefined });
console.log({ nested: { deeper: { deepest: { tooDeep: { x: 1 } } } } });
console.log([1, 'a', null, undefined, true, [2, [3, [4, [5]]]]]);
console.log({ arr: [1, 2, 3], obj: { k: 'v' }, s: "it's", q: 'say "hi"', n: -0 });
console.log({ 'key with space': 1, valid_id: 2, $dollar: 3, '1abc': 4, 123: 5 });
console.log([], [[]], [{}], { a: [] }, { a: {} });
console.log(['a'], ['multi\nline'], 'top level\nstring');
const long = { alpha: 'aaaaaaaaaa', beta: 'bbbbbbbbbb', gamma: 'cccccccccc', delta: 'dddddddddd', eps: 1 };
console.log(long);
console.log(Array.from({ length: 30 }, (_, i) => i));
console.log(Array.from({ length: 8 }, (_, i) => 'item' + i));
console.log(Array.from({ length: 120 }, (_, i) => i % 7));
console.log({ list: Array.from({ length: 10 }, (_, i) => ({ id: i })) });
console.log(new Map([['a', 1], ['b', 2]]), new Set([1, 'x']), new Map(), new Set());
console.log([1.5, -2, 1e21], [undefined, null]);   // (inferred function names in console.log output are not tracked: documented deviation)
