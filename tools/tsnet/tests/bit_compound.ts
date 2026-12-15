// compound bitwise assignments on object properties, array elements, typed arrays and class fields
const o = { f: 0b1010, g: -1 };
o.f |= 0b0101; o.f &= ~0b0010; o.f ^= 0xff; o.f <<= 3; o.f >>= 1; o.f >>>= 1;
o.g >>>= 28; o.g <<= 30; o.g >>= 29;
console.log(o.f, o.g);
const arr = [1, 2, 3, 4];
for (let i = 0; i < arr.length; i++) { arr[i] <<= i * 8; arr[i] |= 0x80; }
console.log(arr.join(), arr.reduce((a, b) => a ^ b, 0));
const u8 = new Uint8Array([200, 100]);
u8[0] <<= 1; u8[1] |= 0x80; u8[1] >>= 1;
console.log(u8.join());
const i16 = new Int16Array([0x7fff]);
i16[0] += 1;
console.log(i16[0]);
class Flags { bits = 0; on(b: number) { this.bits |= 1 << b; return this; } off(b: number) { this.bits &= ~(1 << b); return this; } flip(b: number) { this.bits ^= 1 << b; return this; } }
const f = new Flags().on(0).on(5).on(31).flip(5).flip(6).off(0);
console.log(f.bits, f.bits >>> 0, (f.bits >>> 0).toString(2));
let x = 0xffffffff;
x &= x;
console.log(x, x === -1);
let y = 5.9;
y |= 0;
console.log(y);
