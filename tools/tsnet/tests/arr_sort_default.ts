// default sort: string order, numbers, mixed, undefined at end
console.log([10, 9, 1, 100, 25, -1, -10, 0, 2].sort().join());
console.log([3, 20, 100].sort().join(), [0.5, 0.25, 1e21, 1e-7, 5].sort().join(), [-0, 0, -1].sort().join());
console.log(['b', 'a', 'C', 'B', 'aa', ''].sort().join('|'));
console.log([true, false, true].sort().join(), [NaN, 1, Infinity, -Infinity].sort().join());
const withUndef: (number | undefined)[] = [3, undefined, 1, undefined, 2];
console.log(JSON.stringify(withUndef.sort()), JSON.stringify([undefined, 3, 1].sort((a, b) => (a ?? 0) - (b ?? 0))));
const nested = [[2, 1], [1, 2], [1, 10], [1, 9]];
console.log(JSON.stringify(nested.sort()));
const arr = [5, 1, 4];
const ret = arr.sort();
console.log(ret === arr, arr.join());
const big = Array.from({ length: 25 }, (_, i) => (i * 13) % 25);
console.log(big.sort().join(','));
console.log(big.sort((a, b) => a - b).join(','));
console.log(['x10', 'x9', 'x1', 'X2'].sort().join(), ['é', 'e', 'f', 'E'].sort().join());
const sorted = [3, 1, 2].toSorted();
console.log(sorted.join(), [3, 1, 2].toReversed().join(), [1, 2, 3].with(1, 9).join(), [1, 2, 3, 4].toSpliced(1, 2, 7).join());
