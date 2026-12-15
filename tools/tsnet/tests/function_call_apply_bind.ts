// Function.prototype.call / apply / bind on compiled functions (no dynamic `this`: only the arguments matter)
function f(a: number, b = 10, ...rest: number[]) { return `${a}|${b}|${rest.join(',')}`; }
console.log(f.apply(null, [7, 8, 9]), f.call(null, 1), f.call(null, 1, 2, 3, 4));
console.log(f.apply(null, [5]));
const bound = f.bind(null, 100);
console.log(bound(1), bound(1, 2, 3));
const bound2 = f.bind(null, 1, 2, 3);
console.log(bound2(4, 5));
const g = (x: string, y: number) => x.repeat(y);
console.log(g.call(undefined, 'ab', 3), g.apply(undefined, ['c', 2]), g.bind(undefined)('d', 1));
const h = g.bind(undefined, 'z');
console.log(h(4));
const same = g.bind(null);
console.log(same === g || same('q', 2) === 'qq');
