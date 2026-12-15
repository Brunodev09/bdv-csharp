// CRC32 table-driven, Morton (Z-order) encode/decode, gray codes, bit reversal
const table = new Array<number>(256);
for (let n = 0; n < 256; n++) { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1; table[n] = c >>> 0; }
const crc32 = (s: string) => { let c = 0xffffffff; for (let i = 0; i < s.length; i++) c = table[(c ^ s.charCodeAt(i)) & 0xff] ^ (c >>> 8); return (c ^ 0xffffffff) >>> 0; };
for (const s of ['', 'a', 'abc', 'The quick brown fox jumps over the lazy dog', '123456789']) console.log(JSON.stringify(s), crc32(s), crc32(s).toString(16));
const part1by1 = (n: number) => { n &= 0xffff; n = (n | (n << 8)) & 0x00ff00ff; n = (n | (n << 4)) & 0x0f0f0f0f; n = (n | (n << 2)) & 0x33333333; n = (n | (n << 1)) & 0x55555555; return n >>> 0; };
const compact1by1 = (n: number) => { n &= 0x55555555; n = (n ^ (n >>> 1)) & 0x33333333; n = (n ^ (n >>> 2)) & 0x0f0f0f0f; n = (n ^ (n >>> 4)) & 0x00ff00ff; n = (n ^ (n >>> 8)) & 0x0000ffff; return n; };
const morton = (x: number, y: number) => (part1by1(x) | (part1by1(y) << 1)) >>> 0;
for (const [x, y] of [[0, 0], [1, 0], [0, 1], [3, 5], [255, 255], [65535, 0], [12345, 54321]]) { const m = morton(x, y); console.log(x, y, m, compact1by1(m), compact1by1(m >>> 1)); }
const gray = (n: number) => n ^ (n >>> 1);
const ungray = (g: number) => { let n = g; for (let s = 1; s < 32; s <<= 1) n ^= n >>> s; return n; };
console.log(Array.from({ length: 16 }, (_, i) => gray(i).toString(2).padStart(4, '0')).join(' '), ungray(gray(1000)), ungray(gray(123456)));
const rev = (n: number) => { let r = 0; for (let i = 0; i < 32; i++) { r = (r << 1) | (n & 1); n >>>= 1; } return r >>> 0; };
console.log(rev(1), rev(0x80000000), rev(0x12345678).toString(16), rev(rev(0xcafebabe)) === 0xcafebabe);
