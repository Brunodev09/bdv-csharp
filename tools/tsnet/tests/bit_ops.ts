// bitwise operators with negatives, large numbers, NaN, Infinity, fractions
const vals: number[] = [0, -0, 1, -1, 5, -5, 255, 2 ** 31 - 1, 2 ** 31, -(2 ** 31), -(2 ** 31) - 1, 2 ** 32, 2 ** 32 + 7, -(2 ** 32) - 7, 2 ** 53, 2 ** 53 + 2, 1e21, -1e21, 3.9, -3.9, 0.5, -0.5, NaN, Infinity, -Infinity, 4294967295, 4294967296.5, 1e10, -1e10];
for (const v of vals) {
  console.log(String(v), '|', v | 0, v & 0xff, v ^ 0x55, ~v, v << 1, v >> 1, v >>> 0, v >>> 1, v << 31, v >> 31, v >>> 31);
}
console.log(5 & 3, 5 | 3, 5 ^ 3, ~5, -5 & 3, -5 | 3, -5 ^ 3, -5 & -3, 0xf0f0f0f0 & 0x0ff00ff0, 0xf0f0f0f0 | 0, 0xf0f0f0f0 >>> 0);
console.log(1 << 32, 1 << 33, 1 << -1, 1 >> 32, -1 >>> 32, -1 >>> 33, 8 >> -30, 1 << 31, (1 << 31) >>> 0, 1 << 30 << 2);
console.log(~~NaN, ~NaN, ~Infinity, NaN | 5, Infinity & 7, -Infinity >>> 0, ~-1, ~~-1.9, ~~2147483648, ~~4294967297);
let h = 0;
h |= 0x10; h &= 0x18; h ^= 0xff; h <<= 4; h >>= 2; h >>>= 1;
console.log(h);
let neg = -123456789;
neg >>>= 3; console.log(neg); neg <<= 10; console.log(neg); neg >>= 5; console.log(neg);
const flags = { a: 1 << 0, b: 1 << 1, c: 1 << 2, d: 1 << 30, e: 1 << 31 };
let mask = flags.a | flags.c | flags.e;
console.log(mask, mask >>> 0, (mask & flags.c) !== 0, (mask & flags.b) !== 0, (mask & flags.e) !== 0, mask & ~flags.a, (mask & ~flags.e) >>> 0);
console.log((0x12345678 >>> 24) & 0xff, (0x12345678 >>> 16) & 0xff, (0x12345678 >> 8) & 0xff, 0x12345678 & 0xff, (-0x12345678 >>> 24) & 0xff);
