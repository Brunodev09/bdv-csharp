// spreading arrays into parameters, rest + defaults interplay, too many/too few args via spread, apply/call
function f(a: number, b = 10, ...rest: number[]) { return `${a}|${b}|${rest.join(',')}`; }
const arr = [1, 2, 3, 4];
console.log(f(...(arr as [number, ...number[]])), f(...([5] as [number])), f(arr[0], undefined, ...arr));
const max = Math.max(...arr), min = Math.min(...arr);
console.log(max, min);
function variadic(...args: unknown[]) { return args.length + ':' + args.map(a => (a === undefined ? 'u' : String(a))).join(''); }
console.log(variadic(), variadic(undefined), variadic(...[1, undefined, 3]), variadic(...'ab', ...[null]));
const pts: [number, number][] = [[1, 2], [3, 4]];
const add = (x: number, y: number) => x + y;
console.log(pts.map(p => add(...p)).join(), pts.map(([x, y]) => add(y, x)).join());
class Calc { base = 5; addTo(n: number) { return this.base + n; } }
const c = new Calc();
const m = c.addTo;
console.log(c.addTo(1), c.addTo(2), c.addTo(3));
