// spreads, entries/keys/values, reverse, Array.from with map
const a = [3, 1, 2];
const b = [...a, ...a.map(x => x * 10), ...'hi', ...new Set([7, 7, 8])];
console.log(JSON.stringify(b), b.length);
console.log(Math.max(...a), Math.min(...a, -1), [...a].reverse().join(), a.join(), [...[...a]].length);
for (const [i, v] of a.entries()) console.log('entry', i, v);
console.log(JSON.stringify([...a.keys()]), JSON.stringify([...a.values()]), JSON.stringify(Array.from(a.entries())));
const it = a.values();
console.log(JSON.stringify(it.next()), JSON.stringify(it.next()), JSON.stringify(it.next()), JSON.stringify(it.next()));
const r = [1, 2, 3, 4];
const rr = r.reverse();
console.log(rr === r, r.join(), [].reverse().length, [1].reverse().join());
function sum(...nums: number[]) { return nums.reduce((s, x) => s + x, 0); }
console.log(sum(...a), sum(...a, ...a), sum(), sum(...Array.from({ length: 10 }, (_, i) => i)));
const obj = { list: [1, 2] };
const copy = { ...obj, list: [...obj.list, 3] };
console.log(JSON.stringify(obj), JSON.stringify(copy), obj.list === copy.list);
const matrix = [[1, 2], [3, 4]];
const shallow = [...matrix];
shallow[0][0] = 99;
shallow[1] = [0, 0];
console.log(JSON.stringify(matrix), JSON.stringify(shallow));
console.log(JSON.stringify(Array.from({ length: 3 }, (_, i) => [i, i * i])), JSON.stringify(Array.from([1, 2, 3].entries(), ([i, v]) => i * v)));
