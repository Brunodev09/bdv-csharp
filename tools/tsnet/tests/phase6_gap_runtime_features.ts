// built-ins tsnet now implements instead of refusing (docs/TSNET.md §12): setTimeout's extra arguments, concat with a
// spread, and the console methods beyond log / error / warn (count, dir, assert)
setTimeout((a: number, b: string) => console.log('timeout args', a, b), 0, 7, 'x');
setTimeout(() => console.log('timeout plain'), 0);
const base = [0];
console.log(base.concat(...[[1, 2], [3]]));
const mixed: (number | number[])[] = [5, [6, 7]];
console.log(base.concat(...mixed));
const words = ['a'];
const more: string[][] = [['b', 'c'], ['d']];
console.log(words.concat(...more, ['e']).join(''));
console.count();
console.count();
console.count('x');
console.countReset();
console.count();
console.dir({ a: 1, b: [2, 3] });
console.assert(true, 'never printed');
console.log('end');
