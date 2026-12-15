// IIFE, function expressions, hoisting of function declarations, named function expressions
console.log(hoisted(3));
function hoisted(n: number): number { return n * 2; }
const r1 = (function () { return 'iife1'; })();
const r2 = (() => 'iife2')();
const r3 = (function fact(n: number): number { return n <= 1 ? 1 : n * fact(n - 1); })(5);
const mod = (() => { let priv = 0; return { inc: () => ++priv, get: () => priv }; })();
mod.inc(); mod.inc();
console.log(r1, r2, r3, mod.get());
const fnExpr = function named() { return typeof named; };
console.log(fnExpr());
const arrowObj = () => ({ a: 1 });
console.log(JSON.stringify(arrowObj()), typeof arrowObj, typeof hoisted);
function outer() { return inner(); function inner() { return 'inner-hoisted'; } }
console.log(outer());
const results: string[] = [];
for (const f of [function a() { return 'a'; }, () => 'b', () => String(hoisted(21))]) results.push(String(f()));
console.log(results.join());
const voided = (() => { results.push('side'); })();
console.log(voided, results.length);
let lazy: (() => number) | undefined;
console.log(lazy?.() ?? 'no fn');
lazy = () => 7;
console.log(lazy?.() ?? 'no fn');
const table: { [k: string]: (x: number) => number } = { double: x => x * 2, negate: x => -x };
console.log(Object.keys(table).map(k => `${k}(5)=${table[k](5)}`).join(' '));
