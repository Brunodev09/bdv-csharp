// shift counts are taken mod 32 (incl. negative and fractional counts), shifts of non-int32 operands
const xs = [1, -1, 0x80000000, 0xdeadbeef, 3.7, -3.7, 2 ** 40 + 5, NaN];
const ns = [0, 1, 31, 32, 33, 63, 64, -1, -31, 1.9, 100];
for (const x of xs) console.log(String(x).padStart(13), ns.map(n => `${x << n}|${x >> n}|${x >>> n}`).join(' '));
let v = 1;
for (let i = 0; i < 34; i += 3) { console.log(i, v << i, (v << i) >>> 0, 1 << (i % 32)); }
