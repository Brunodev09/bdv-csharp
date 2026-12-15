// less common array APIs: lastIndexOf from, findLast*, at, with/toSorted/toReversed/toSpliced, Array.from(iter), keys on empty
const a = [1, 2, 3, 2, 1];
console.log(a.lastIndexOf(2), a.lastIndexOf(2, 2), a.lastIndexOf(2, -3), a.lastIndexOf(9), a.indexOf(1, -1), a.indexOf(1, 10));
console.log(a.findLast(x => x > 1), a.findLastIndex(x => x > 1), a.findLast(x => x > 10), a.at(-0), a.at(2.7));
const b = a.toSorted((x, y) => y - x), c = a.toReversed(), d = a.with(-1, 100), e = a.toSpliced(1, 3);
console.log(a.join(), b.join(), c.join(), d.join(), e.join());
console.log(JSON.stringify([...[].keys()]), JSON.stringify([...['x', 'y'].keys()]), JSON.stringify(Array.from([1, 2, 3].entries()).flat()));
console.log([3, 1, 2].includes(2, -1), [3, 1, 2].includes(3, -100), [[1]].flat(0).length, ['a', ['b', ['c']]].flat(Infinity).join(''));
const arr = [5, 6, 7];
try { arr.with(5, 1); } catch (e) { console.log((e as Error).name); }
console.log(Array.from({ length: 3 }).length, Array.from({ length: 2 }, () => 'z').join());
console.log([1, 2, 3].some((x, i, arr) => arr.length !== 3), [10, 20].every((x, i) => x === (i + 1) * 10), [].every(x => x));
