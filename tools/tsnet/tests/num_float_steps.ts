// accumulating float steps printed with default formatting (shortest round-trip on every value)
const out: string[] = [];
for (let x = 0; x < 1; x += 0.1) out.push(String(x));
console.log(out.join(' '));
out.length = 0;
for (let x = 1; x > 0; x -= 0.15) out.push(String(x));
console.log(out.join(' '));
out.length = 0;
let y = 1;
for (let i = 0; i < 12; i++) { y *= 1.1; out.push(String(y)); }
console.log(out.join(' '));
out.length = 0;
let z = 100;
for (let i = 0; i < 12; i++) { z /= 3; out.push(String(z)); }
console.log(out.join(' '));
const thirds = Array.from({ length: 10 }, (_, i) => i / 3);
console.log(thirds.join(' '));
const sevenths = Array.from({ length: 8 }, (_, i) => (i * 1e-3) / 7);
console.log(sevenths.join(' '));
const big = Array.from({ length: 8 }, (_, i) => 1e15 / 7 * 10 ** i);
console.log(big.join(' '));
const pw = Array.from({ length: 12 }, (_, i) => 0.1 ** i);
console.log(pw.join(' '));
console.log([0.1 * 0.1, 0.1 * 0.2, 0.3 * 3, 1.1 * 3, 4.35 * 100, 1.15 * 100, 8.2 - 0.2, 0.3 - 0.1, 9.95 * 10].join(' '));
