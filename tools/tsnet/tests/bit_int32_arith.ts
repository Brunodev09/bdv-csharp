// int32 wrapping arithmetic with |0 after each op (asm.js style), Math.imul vs naive multiply
const vals = [0x7fffffff, -0x80000000, 0x12345678, -1, 65535, 65536, 46341, 123456789];
for (const a of vals) for (const b of [1, 2, -1, 65536, 0x7fffffff, 46341]) {
  const add = (a + b) | 0, sub = (a - b) | 0, naive = (a * b) | 0, imul = Math.imul(a, b), div = (a / b) | 0, mod = (a % b) | 0;
  if (naive !== imul || a === 46341) console.log(a, b, add, sub, naive, imul, div, mod);
}
let h = 0;
for (let i = 0; i < 100; i++) h = (h * 31 + i * 1000003) | 0;
let h2 = 0;
for (let i = 0; i < 100; i++) h2 = (Math.imul(h2, 31) + i * 1000003) | 0;
console.log(h, h2, h === h2);
const u32 = (x: number) => x >>> 0;
console.log(u32(-1), u32(2 ** 32), u32(2 ** 32 + 1), u32(-(2 ** 32) - 1), u32(1.9), u32(-1.9), u32(1e21), u32(NaN));
const i32 = (x: number) => x | 0;
console.log(i32(2 ** 31), i32(2 ** 31 - 1), i32(-(2 ** 31) - 1), i32(2 ** 32 - 1), i32(1e10), i32(-1e10), i32(Number.MAX_SAFE_INTEGER), i32(Infinity));
let acc = 1;
for (let i = 0; i < 40; i++) acc = (acc * 3) | 0;
console.log(acc, 3 ** 40, (3 ** 40) | 0);
