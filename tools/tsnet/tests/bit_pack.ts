// bit packing / unpacking typical of game code (colors, grid coords, flags)
const rgba = (r: number, g: number, b: number, a: number) => ((r & 255) << 24 | (g & 255) << 16 | (b & 255) << 8 | (a & 255)) >>> 0;
const unpack = (c: number) => [(c >>> 24) & 255, (c >>> 16) & 255, (c >>> 8) & 255, c & 255];
for (const c of [rgba(255, 0, 0, 255), rgba(18, 52, 86, 120), rgba(255, 255, 255, 255), rgba(0, 0, 0, 0), rgba(300, -1, 128.7, 64)]) {
  console.log(c, c.toString(16).padStart(8, '0'), unpack(c).join(','), c | 0);
}
const key = (x: number, y: number) => ((x & 0xffff) << 16) | (y & 0xffff);
const unkey = (k: number) => [k >> 16, (k << 16) >> 16];
for (const [x, y] of [[0, 0], [1, 2], [-1, -2], [32767, -32768], [100, -100], [-5, 7]]) {
  const k = key(x, y);
  console.log(x, y, k, unkey(k).join(','));
}
let bits = 0;
for (const i of [0, 3, 5, 31, 30, 3]) bits ^= 1 << i;
const set: number[] = [];
for (let i = 0; i < 32; i++) if ((bits >>> i) & 1) set.push(i);
console.log(bits, bits >>> 0, set.join(','));
function popcount(n: number) { n = n - ((n >>> 1) & 0x55555555); n = (n & 0x33333333) + ((n >>> 2) & 0x33333333); return (Math.imul((n + (n >>> 4)) & 0x0f0f0f0f, 0x01010101) >>> 24); }
console.log(popcount(0), popcount(1), popcount(-1), popcount(0xf0f0), popcount(bits), popcount(2 ** 31));
const lowbit = (n: number) => n & -n;
console.log(lowbit(12), lowbit(-8), lowbit(0), lowbit(2 ** 31), 31 - Math.clz32(1000), 31 - Math.clz32(1));
console.log((5).toString(2).padStart(8, '0'), (-5 >>> 0).toString(2), (-5 >>> 24).toString(16), (~0 >>> 0).toString(16));
