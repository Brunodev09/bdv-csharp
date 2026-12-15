// Functions with a rest parameter called through a dynamic value: the remaining arguments are packed into the rest array
const f: any = (...xs: number[]) => xs.length;
console.log(f(1, 2, 3));
const g: unknown = console.log;
(g as any)('a', 'b');
function outer() {
  function inner(a: number, ...more: number[]) { return a + more.length; }
  const h: any = inner;
  return h(10, 1, 2, 3);
}
console.log(outer());
const k: any = function (first: string, ...rest: string[]) { return first + rest.join('+'); };
console.log(k('x', 'y', 'z'), k('only'));
const asyncRest: any = async (...xs: number[]) => xs.reduce((a, b) => a + b, 0);
asyncRest(1, 2, 3).then((v: number) => console.log('async', v));
// rest methods forwarded between typed signatures and function values
interface Logger { log(prefix: string, ...xs: number[]): string }
const lg: Logger = { log(prefix, ...xs) { return prefix + xs.join('|'); } };
console.log(lg.log('a', 1, 2, 3));
const anyLg: any = lg;
console.log(anyLg.log('b', 4, 5));
class Sink { put(tag: string, ...vals: number[]): string { return 'class ' + tag + vals.length; } }
const sk: Sink = { put(tag: string, ...vals: number[]) { return 'literal ' + tag + vals.join(','); } };
console.log(sk.put('t', 1, 2), sk instanceof Sink, new Sink().put('u', 1));
type Fn = (...a: number[]) => number;
const sum: Fn = (...a) => a.reduce((x, y) => x + y, 0);
const asAny: any = sum;
const back = asAny as (...a: number[]) => number;
console.log(back(1, 2, 3), asAny(4, 5), back());
interface Gen { pick<T>(...xs: T[]): T }
const gp: Gen = { pick: (...xs: any[]) => xs[xs.length - 1] };
console.log(gp.pick(1, 2, 3), gp.pick("a", "b"));
const viaApply = (sum as any).apply(null, [1, 2, 3, 4]);
const viaCall = (sum as any).call(null, 5, 6);
console.log(viaApply, viaCall);
