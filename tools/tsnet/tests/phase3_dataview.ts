// tsnet phase 3: ArrayBuffer + DataView (a WAV header written field by field, read back through typed arrays)
const n = 4, SR = 22050;
const buf = new ArrayBuffer(44 + n * 2), v = new DataView(buf);
const w = (o: number, s: string) => { for (let i = 0; i < s.length; i++) v.setUint8(o + i, s.charCodeAt(i)); };
w(0, 'RIFF'); v.setUint32(4, 36 + n * 2, true); w(8, 'WAVE'); w(12, 'fmt '); v.setUint32(16, 16, true); v.setUint16(20, 1, true); v.setUint16(22, 1, true);
v.setUint32(24, SR, true); v.setUint32(28, SR * 2, true); v.setUint16(32, 2, true); v.setUint16(34, 16, true); w(36, 'data'); v.setUint32(40, n * 2, true);
const d = [0, 0.5, -1, 1.5];
for (let i = 0; i < n; i++) v.setInt16(44 + i * 2, Math.max(-1, Math.min(1, d[i])) * 32767, true);
const bytes = new Uint8Array(buf);
console.log(buf.byteLength, v.byteLength, Array.from(bytes.subarray(0, 12)).join(','), Array.from(bytes.subarray(44)).join(','));
console.log(v.getUint32(4, true), v.getUint32(4), v.getInt16(46, true), v.getInt16(48, true), v.getUint16(48, true), v.getUint8(0));
const f = new DataView(new ArrayBuffer(16), 4, 8);
f.setFloat32(0, Math.PI); f.setFloat64(0, -2.5, true);
console.log(f.byteOffset, f.byteLength, f.getFloat64(0, true), f.getFloat32(0, true).toFixed(4), f.getInt8(7));
const samples = new Int16Array(buf, 44, n);
console.log(Array.from(samples).join(','));
try { v.getInt32(42); console.log('no error'); } catch (e) { console.log((e as Error).name); }
