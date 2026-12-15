// default params referencing earlier params, rest params, optional params, arguments count
function f1(a: number, b = a * 2, c = a + b) { return [a, b, c].join(); }
console.log(f1(1), f1(1, 5), f1(1, undefined, 9), f1(2, 0));
function f2(a?: number, b?: string) { return `${a}|${b}|${a === undefined}|${b ?? 'dflt'}`; }
console.log(f2(), f2(1), f2(undefined, 'x'), f2(0, ''));
function f3(first: string, ...rest: number[]) { return `${first}:${rest.length}:${rest.join('+')}:${rest.reduce((s, x) => s + x, 0)}`; }
console.log(f3('a'), f3('b', 1), f3('c', 1, 2, 3), f3('d', ...[4, 5], 6));
let counter = 0;
function f4(v = ++counter) { return v; }
console.log(f4(), f4(), f4(100), f4(), counter);
function f5({ x = 1, y = 2 }: { x?: number; y?: number } = {}) { return x * 10 + y; }
console.log(f5(), f5({}), f5({ x: 5 }), f5({ y: 7, x: 3 }));
function f6(a: number, b: number = a, ...c: number[]) { return a + b + c.length; }
console.log(f6(1), f6(1, 2), f6(1, 2, 3, 4));
const f7 = (n: number, acc: number[] = []): number[] => (n <= 0 ? acc : f7(n - 1, [...acc, n]));
console.log(f7(4).join(), f7(0).length);
function f8(a: number, b = () => a) { a = 99; return b(); }
console.log(f8(1));
function f9(arr: number[] = [], obj: { n: number } = { n: 0 }) { arr.push(1); obj.n++; return arr.length + obj.n; }
console.log(f9(), f9(), f9([5, 5]));
const f10 = (...args: (string | number)[]) => args.length + ':' + args.map(a => typeof a).join('');
console.log(f10(), f10(1, 'a', 2), f10(...'xyz'));
