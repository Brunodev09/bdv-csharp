// spreading iterables into calls/constructors, Array.from with map index, destructuring from generators
function* gen() { yield 3; yield 1; yield 4; yield 1; yield 5; }
console.log(Math.max(...gen()), Math.min(...gen()), new Set(gen()).size, [...new Set(gen())].join(), Array.from(gen(), (v, i) => v * i).join());
const [a, b, ...rest] = gen();
console.log(a, b, rest.join());
const sum = (...xs: number[]) => xs.reduce((s, x) => s + x, 0);
console.log(sum(...gen()), sum(...gen(), ...[10, 20]), sum(...new Set([1, 1, 2])), sum(...new Map([[1, 2]]).values()));
function* pairsGen() { yield ['a', 1] as [string, number]; yield ['b', 2] as [string, number]; }
const m = new Map(pairsGen());
console.log(JSON.stringify([...m]));
const s = 'hello';
console.log(String.fromCharCode(...Array.from(s, c => c.charCodeAt(0) + 1)), Array.from(s.matchAll(/l/g), x => x.index).join());
const matrix = [[1, 2, 3], [4, 5, 6]];
const transposed = matrix[0].map((_, i) => matrix.map(r => r[i]));
console.log(JSON.stringify(transposed), Math.max(...matrix.flat()));
function* oneUndef() { yield undefined; }
const [x = 'dx', y = 'dy'] = oneUndef();
console.log(x, y);
