// built-ins LATTICE-12 uses: number toLocaleString('en-US'), btoa / atob, .at(), replaceAll, Object.fromEntries,
// padStart, Math helpers, DataView over an ArrayBuffer
for (const n of [0, 7, 1234, 1234567, -9876543, 1234.5, 0.125, 1e21, 12345.6789]) console.log(n.toLocaleString('en-US'), n.toLocaleString());
const bytes = new Uint8Array([0, 1, 2, 250, 251, 252, 72, 105]);
let bin = '';
for (const b of bytes) bin += String.fromCharCode(b);
const b64 = btoa(bin);
console.log(b64, btoa('LATTICE-12'), atob(b64).length, atob('SGk=') , [...atob(b64)].map(c => c.charCodeAt(0)).join());
const xs = [3, 1, 4, 1, 5];
console.log(xs.at(-1), xs.at(0), xs.at(9), 'hello'.at(-2), 'a-b-c'.replaceAll('-', '+'), Object.fromEntries([['a', 1], ['b', 2]]).b);
console.log('7'.padStart(3, '0'), 'x'.padEnd(4, '.') + '|', Math.fround(0.1), Math.clz32(1), Math.imul(0x7fffffff, 3), Math.hypot(3, 4), Math.log2(1024), Math.trunc(-4.7), Math.sign(-0.5));
const buf = new ArrayBuffer(8);
const dv = new DataView(buf);
dv.setInt16(0, -2, true); dv.setUint32(2, 0xdeadbeef, false); dv.setUint8(6, 255);
console.log(dv.getInt16(0, true), dv.getUint32(2, false).toString(16), dv.getUint8(6), new Uint8Array(buf).join());
console.log((1234.5).toFixed(1), (0.000001234).toPrecision(3), (255).toString(16).padStart(4, '0'), Number('0x1f'), parseInt('077', 8));
