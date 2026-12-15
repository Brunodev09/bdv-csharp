// length manipulation, push/pop/shift/unshift return values, indexing out of range
const a = [1, 2, 3, 4, 5];
a.length = 3;
console.log(JSON.stringify(a), a.length);
a.length = 0;
console.log(JSON.stringify(a), a[0]);
const b: number[] = [];
console.log(b.push(1), b.push(2, 3), b.unshift(0), b.unshift(-2, -1), JSON.stringify(b));
console.log(b.pop(), b.shift(), JSON.stringify(b), b.length);
const empty: number[] = [];
console.log(empty.pop(), empty.shift(), empty.length, empty[5], empty.at(0));
const c = [10, 20, 30];
console.log(c[-1], c[3], c[1.5 as number], c.at(-1), c.at(-4), c[c.length - 1]);
const stack: string[] = [];
for (const ch of '(()(()))') { if (ch === '(') stack.push(ch); else stack.pop(); }
console.log(stack.length);
const queue = [1];
let processed = 0;
while (queue.length && processed < 20) { const v = queue.shift()!; processed++; if (v < 8) queue.push(v * 2, v * 2 + 1); }
console.log(processed, queue.join());
const d = [1, 2, 3];
d.length = 5;
d.fill(0, 3);
console.log(JSON.stringify(d), d.length);
const e = [1, 2, 3];
e.splice(0, e.length);
console.log(e.length, JSON.stringify(e));
