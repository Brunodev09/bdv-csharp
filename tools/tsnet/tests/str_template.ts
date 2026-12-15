// template literals with all kinds of values
const n = 42, f = 3.14, z = -0, big = 1e21, small = 1e-7, nan = NaN, inf = -Infinity;
console.log(`${n} ${f} ${z} ${big} ${small} ${nan} ${inf}`);
const nl = null, un = undefined, t = true, fa = false;
console.log(`${nl} ${un} ${t} ${fa}`);
const arr = [1, [2, 3], null, undefined, 'x'];
console.log(`arr=${arr} empty=${[]} nested=${[[[]]]} one=${[5]}`);
const obj = { a: 1 };
console.log(`obj=${obj} fn=${typeof (() => 1)}`);
class P { constructor(public x: number, public y: number) {} toString() { return `P(${this.x},${this.y})`; } }
console.log(`point=${new P(1, 2)} arr=${[new P(3, 4), new P(5, 6)]}`);
const name = 'World';
console.log(`Hello, ${name}! ${`nested ${`deeper ${n * 2}`}`} ${name.length > 3 ? `long ${name}` : 'short'}`);
console.log(`multi
line
  indented`);
console.log(`escapes: \` \${not} \\ \n tab\tend \u0041 \x42`);
console.log(`${1 + 1}${'a' + 'b'}${n > 40}${[1, 2].map(x => x * 2)}${(() => 'iife')()}`);
console.log(`${0.1 + 0.2}`, `${2 ** 53 + 1}`, `${(123.456).toFixed(1)}`);
let s = '';
for (let i = 0; i < 5; i++) s += `${i}${i % 2 ? 'o' : 'e'},`;
console.log(s);
