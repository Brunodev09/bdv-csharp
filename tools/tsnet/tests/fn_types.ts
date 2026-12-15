// function types assigned across shapes, overloads, optional callbacks, void returns
type Unary = (x: number) => number;
type Binary = (x: number, y: number) => number;
type Handler = (evt: { type: string; x?: number }) => void;
const u: Unary = x => x + 1;
const b: Binary = (x, y) => x * y;
const useBinaryAsLooser: (x: number, y: number) => number = u;
console.log(useBinaryAsLooser(5, 100), b(3, 4));
const log: string[] = [];
const handlers: Handler[] = [e => log.push(e.type), () => log.push('noarg'), (e) => { if (e.x !== undefined) log.push('x=' + e.x); }];
for (const h of handlers) { h({ type: 'click', x: 3 }); h({ type: 'key' }); }
console.log(log.join(' '));
function overload(x: string): string;
function overload(x: number): number;
function overload(x: string | number): string | number { return typeof x === 'string' ? x.toUpperCase() : x * 2; }
console.log(overload('abc'), overload(21));
function run(cb?: (n: number) => string) { return cb ? cb(1) : 'none'; }
console.log(run(), run(n => 'got' + n), run(undefined));
const methods = { greet(name: string) { return 'hi ' + name; } };
const detached: (n: string) => string = methods.greet;
console.log(detached('bo'));
type Reducer<S, A> = (s: S, a: A) => S;
const counter: Reducer<number, { kind: 'inc' } | { kind: 'add'; n: number }> = (s, a) => (a.kind === 'inc' ? s + 1 : s + a.n);
console.log([{ kind: 'inc' as const }, { kind: 'add' as const, n: 10 }, { kind: 'inc' as const }].reduce(counter, 0));
const generic = <T,>(x: T): T[] => [x, x];
const asNum: (x: number) => number[] = generic;
console.log(asNum(3).join(), generic('s').join(''));
