// loop edge cases: modifying loop counter inside body, for-of over string with break, nested loops with shared vars
const out: string[] = [];
for (let i = 0; i < 10; i++) { if (i === 2) i += 3; out.push(String(i)); }
console.log(out.join()); out.length = 0;
for (let i = 10; i > 0; i -= 3) out.push(String(i));
console.log(out.join()); out.length = 0;
for (let i = 0, j = 10; i <= j; i++, j--) out.push(`${i}${j}`);
console.log(out.join()); out.length = 0;
let k = 0;
for (; k < 100; k += k + 1);
console.log(k);
for (const ch of 'abc,def') { if (ch === ',') break; out.push(ch.toUpperCase()); }
console.log(out.join('')); out.length = 0;
let x = 0;
while (true) { x++; if (x % 2) continue; if (x > 8) break; out.push(String(x)); }
console.log(out.join()); out.length = 0;
let n = 27, steps = 0;
while (n !== 1) { n = n % 2 ? 3 * n + 1 : n / 2; steps++; }
console.log(steps);
const arr = [1, 2, 3];
for (const v of arr) { if (arr.length < 6) arr.push(v * 10); }
console.log(arr.join());
let total = 0;
for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) { if (j > i) break; total += i * 3 + j; }
console.log(total);
for (let i = 0; i < 3; i++) { const i2 = i * 2; setTimeout(() => out.push(`t${i}:${i2}`), 0); }
setTimeout(() => console.log(out.join(' ')), 5);
let floatLoop = 0;
for (let f = 0; f !== 1 && floatLoop < 20; f += 0.25) floatLoop++;
console.log(floatLoop);
