// toString(radix)
const vals: number[] = [0, 1, -1, 255, -255, 256, 1e6, 2 ** 31, 2 ** 32, -(2 ** 31), 2 ** 53, 123456789, 35, 36, 0.5, 0.25, 0.1, -0.75, 3.14159, 1 / 3, 1e21, NaN, Infinity, -Infinity];
for (const v of vals) {
  console.log(String(v), v.toString(2), v.toString(8), v.toString(16), v.toString(36));
}
for (let r = 2; r <= 36; r += 5) console.log(r, (1000).toString(r), (-1000).toString(r), (12.5).toString(r));
console.log((255).toString(16).toUpperCase().padStart(4, '0'), (0xdeadbeef).toString(16), (0xdeadbeef >>> 0).toString(2).length);
console.log(Number('0b1010'), Number('0o17'), Number('0xFF'), 0b1010, 0o17, 0xff, 1_000_000, 0x7fff_ffff);
try { (10).toString(1); } catch (e) { console.log((e as Error).name); }
try { (10).toString(37); } catch (e) { console.log((e as Error).name); }
