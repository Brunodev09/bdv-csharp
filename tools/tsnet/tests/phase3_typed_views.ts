// tsnet phase 3: typed arrays viewing another element type's storage (`new Uint32Array(u8.buffer)`, offsets, lengths),
// live in both directions, plus JS's RangeErrors for misaligned / out-of-bounds views
const show = (a: ArrayLike<number>) => Array.from(a).join(',');

// pixels: 32-bit writes seen through the bytes (little-endian ABGR), byte writes seen through the words
const px = new Uint8Array(4 * 3);
const p32 = new Uint32Array(px.buffer);
p32[0] = 0xff112233; p32[2] = 0x80402010;
p32.fill(0x01020304, 1, 2);
console.log('u32 -> u8', show(px), p32.length);
px[4] = 255; px[11] = 1;
console.log('u8 -> u32', show(p32), p32[1].toString(16), p32[3], p32[-1]);

// float bits
const f1 = new Float32Array(2), bits = new Uint32Array(f1.buffer), bytes = new Uint8Array(f1.buffer);
f1[0] = 1; f1[1] = -2.5;
console.log('float bits', bits[0].toString(16), bits[1].toString(16), show(bytes));
bits[0] = 0x7f800000;
console.log('inf', f1[0], f1.length, bytes.length);

// offsets + lengths, views of views, subarray windows
const base = new Uint8Array(16);
for (let i = 0; i < 16; i++) base[i] = i * 3;
const mid = new Uint16Array(base.buffer, 4, 3);
console.log('u16 view', show(mid), mid.length, mid.byteLength);
mid[1] = 0xbeef;
console.log('after', show(base.subarray(4, 10)));
const i8 = new Int8Array(mid.buffer, 1, 2);
console.log('i8 of u16', show(i8));
const f64 = new Float64Array(new Uint8Array(24).buffer, 8);
f64[0] = Math.PI; f64[1] = -0;
console.log('f64', f64.length, f64[0], Object.is(f64[1], -0), f64[2]);
console.log('buffer', px.buffer === p32.buffer, mid.buffer === base.buffer, mid.byteOffset, i8.byteOffset, base.subarray(2).byteOffset,
  mid.buffer.byteLength, p32.buffer.byteLength, f64.byteOffset, base.subarray(3).buffer === base.buffer);

// round trip through bytes (save / load), the way games serialise typed arrays
const room = new Int32Array([1, -2, 300000, -2147483648]);
const wall = new Float32Array([0.5, 1, 1.25]);
const asBytes = (a: ArrayBufferView) => new Uint8Array(a.buffer, a.byteOffset, a.byteLength);
const enc = (a: ArrayBufferView) => { let s = ''; const u = asBytes(a); for (let i = 0; i < u.length; i++) s += String.fromCharCode(u[i]); return s; };
const dec = (s: string) => { const u = new Uint8Array(s.length); for (let i = 0; i < s.length; i++) u[i] = s.charCodeAt(i); return u; };
const room2 = new Int32Array(dec(enc(room)).buffer), wall2 = new Float32Array(dec(enc(wall)).buffer);
console.log('round trip', show(room2), show(wall2), enc(room).length);
const into = new Float32Array(3);
into.set(new Float32Array(dec(enc(wall)).buffer));
console.log('set', show(into));

// sort / slice / iteration / methods on a cross-type view
const words = new Uint16Array(new Uint8Array([9, 0, 3, 0, 7, 0, 1, 0]).buffer);
console.log('methods', show(words.slice(1, 3)), words.indexOf(7), words.includes(3), [...words].reverse().join(' '), words.reduce((a, b) => a + b, 0));
words.sort();
console.log('sorted', show(words));
const cw = new Uint32Array(8);
const cwView = new Uint8Array(cw.buffer, 4, 16);
cwView.set([1, 2, 3, 4, 5, 6, 7, 8]);
cwView.copyWithin(8, 0, 4);
console.log('copyWithin', show(cw.subarray(0, 5).map(x => x % 65536)));

// JS's errors
for (const f of [
  () => new Uint32Array(new Uint8Array(6).buffer),
  () => new Uint32Array(new Uint8Array(8).buffer, 2),
  () => new Uint16Array(new Uint8Array(8).buffer, 2, 4),
  () => new Uint8Array(new Uint8Array(8).buffer, 9),
]) {
  try { f(); console.log('no error'); } catch (e) { console.log((e as Error).name); }
}
