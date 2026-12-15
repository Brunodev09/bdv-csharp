// flat / flatMap / fill / Array.from / Array.of / new Array(n).fill
const nested = [1, [2, [3, [4, [5]]]], [], [[]], 6];
console.log(JSON.stringify(nested.flat()), JSON.stringify(nested.flat(2)), JSON.stringify(nested.flat(Infinity)), JSON.stringify(nested.flat(0)));
console.log(JSON.stringify([1, 2, 3].flatMap(x => [x, x * 10])), JSON.stringify([1, 2, 3].flatMap(x => (x % 2 ? [] : [[x]]))), JSON.stringify(['a b', 'c'].flatMap(s => s.split(' '))));
console.log(JSON.stringify([1, 2, 3].flatMap((x, i) => (i === 1 ? x : [x, i]))));
console.log(JSON.stringify(new Array(5).fill(0)), JSON.stringify(new Array(3).fill('x')), JSON.stringify([1, 2, 3, 4, 5].fill(9, 1, 3)), JSON.stringify([1, 2, 3, 4, 5].fill(7, -2)), JSON.stringify([1, 2, 3].fill(0, 5)));
const shared = new Array(3).fill([]);
shared[0].push(1);
console.log(JSON.stringify(shared), shared[0] === shared[2]);
const grid = Array.from({ length: 3 }, (_, y) => Array.from({ length: 4 }, (_, x) => x + y * 4));
console.log(JSON.stringify(grid), grid.flat().length);
console.log(JSON.stringify(Array.from('abc')), JSON.stringify(Array.from([1, 2, 3], x => x * x)), JSON.stringify(Array.from(new Set([3, 1, 3, 2]))), JSON.stringify(Array.from(new Map([[1, 'a']]))));
console.log(JSON.stringify(Array.from({ length: 4 }, (_, i) => i * i)), JSON.stringify(Array.of(7)), JSON.stringify(Array.of(1, 2, 3)), new Array(4).length, JSON.stringify(Array(3).fill(null)));
console.log(Array.isArray([]), Array.isArray('abc'), Array.isArray(new Array(2)), Array.isArray({ length: 0 }));
const m = Array.from({ length: 5 }, () => new Array<number>(5).fill(0));
for (let i = 0; i < 5; i++) m[i][i] = 1, m[i][4 - i] = 2;
console.log(m.map(r => r.join('')).join('/'));
const copy = [1, 2, 3, 4, 5];
console.log(JSON.stringify(copy.copyWithin(0, 3)), JSON.stringify([1, 2, 3, 4, 5].copyWithin(1, 0, 2)));
