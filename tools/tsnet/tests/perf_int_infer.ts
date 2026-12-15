// Integer inference edge cases (tsnet: number locals proven to stay int32 become C# int, integer expressions use int
// arithmetic) — every result must still be exactly JS's: overflow past 2^31 continues as a double, -0 survives,
// NaN / fractional / negative indices read undefined, shifts mask their count, >>> is unsigned.

// 1. loop counters and lengths
const xs = [3, 1, 4, 1, 5, 9, 2, 6];
let s1 = 0;
for (let i = 0; i < xs.length; i++) s1 += xs[i] * i;
for (let i = xs.length - 1; i >= 0; i -= 3) s1 += xs[i];
for (let i = 0, n = xs.length; i <= n; i++) s1 += xs[i] ?? 100;          // reads past the end: undefined
console.log(s1, xs[xs.length] ?? 'u', xs[-1] === undefined, xs[1.5] ?? 'u');

// 2. counters that overflow int32 stay exact (they must not be C# ints)
let big = 2147483640;
for (let k = 0; k < 20; k++) big++;
let neg = -2147483640;
for (let k = 0; k < 20; k++) neg--;
let sum = 0;
for (let i = 2147483000; i < 2147483647 + 3; i += 1000) sum += i;
console.log(big, neg, sum, big | 0, neg | 0, big >>> 0);
let acc = 1;
for (let i = 0; i < 40; i++) acc = acc * 3;   // grows past 2^53: a double
console.log(acc, acc % 7);
let p = 1;
for (let i = 0; i < 31; i++) p *= 2;
console.log(p, p - 1, p | 0, -p | 0);

// 3. -0 and NaN never come out of int arithmetic
const z = 0;
const negZero = -z;
const m = -4 % 2;
const prod = 0 * -5;
console.log(Object.is(negZero, -0), Object.is(m, -0), Object.is(prod, -0), 1 / negZero, 1 / prod, 1 / m);
let q = 7;
q = q % 3;
let r = -7;
r = r % 3;
console.log(q, r, Object.is(-6 % 3, -0), 5 % 0, (-5) % 0);
const len = xs.length;
const half = len / 2, third = len / 3;
console.log(half, third, (len / 3) | 0, Math.floor(len / 3), ~~(len / 3), len >> 1, -len >> 1, -len >>> 28);

// 4. bitwise: ToInt32 wrapping, shift counts masked, >>> unsigned
const a = 0x7fffffff, b = -0x80000000;
console.log(a + 1, (a + 1) | 0, a << 1, b >> 31, b >>> 31, b >>> 0, 1 << 32, 1 << 33, 5 >> 33, -1 >>> 0, -1 >>> 32);
let h = 2166136261;
for (const ch of 'tsnet') { h ^= ch.charCodeAt(0); h = Math.imul(h, 16777619) >>> 0; }
let hi = 0;
for (let i = 0; i < 100; i++) { hi = (hi * 31 + i) | 0; hi ^= hi << 13; hi ^= hi >> 17; hi ^= hi << 5; }
console.log(h, hi, Math.imul(0xffffffff, 5), Math.imul(65536, 65536), Math.clz32(0), Math.clz32(-1), Math.clz32(0.5), 3.7 | 0, -3.7 | 0, NaN | 0, Infinity | 0, 2 ** 32 + 5 | 0);
let bits = 0;
bits |= 1 << 3; bits |= 1 << 31; bits &= ~(1 << 3); bits ^= 0xff; bits <<= 1; bits >>= 2;
console.log(bits, bits >>> 0, (bits & 0xffff).toString(16));

// 5. indexing typed arrays with ints: negative / past the end / -0 / fractional
const ta = new Int32Array(4);
const fa = new Float32Array([1.5, -0, NaN, 2]);
for (let i = -2; i < 7; i++) ta[i] = i * 10;
let tsum = 0;
for (let i = -2; i < 7; i++) tsum += ta[i] ?? 1000;
const negIdx = -1;
console.log([...ta].join(), tsum, ta[negIdx] === undefined, fa[1], Object.is(fa[1], -0), fa[2], fa[-0], fa[4] ?? "u4", fa[0.5] ?? "u05", fa[negIdx] === undefined);
const u8 = new Uint8Array(3);
for (let i = 0; i < 3; i++) u8[i] = 250 + i * 3;   // wraps
const u16 = new Uint16Array(2);
let w = 70000;
u16[0] = w; u16[1] = -1;
console.log([...u8].join(), [...u16].join());

// 6. Math on ints
const lo = -7, hiV = 12;
console.log(Math.abs(lo), Math.min(lo, hiV, 3), Math.max(lo, hiV, 3), Math.floor(lo), Math.round(hiV), Math.abs(-2147483648), Math.min(), Math.max());
let mn = 100;
for (let i = 0; i < 10; i++) mn = Math.min(mn, i * 7 - 20);
console.log(mn);

// 7. strings: length / indexOf / charCodeAt
const str = 'hello, world';
let vowels = 0;
for (let i = 0; i < str.length; i++) if ('aeiou'.indexOf(str[i]) >= 0) vowels++;
const at = str.indexOf('o'), last = str.lastIndexOf('o'), none = str.indexOf('z');
console.log(vowels, at, last, none, str.charCodeAt(at), str.charCodeAt(99), str[at + 100] ?? 'u');

// 8. closures capture int counters; per-iteration bindings
const fs: (() => number)[] = [];
for (let i = 0; i < 4; i++) fs.push(() => i * i);
let shared = 0;
const bump = () => { shared += 2; return shared; };
bump(); bump();
console.log(fs.map(f => f()).join(), shared, bump());

// 9. conditional / logical with ints, ints as map keys and in templates, switch on an int
const pick = xs.length > 5 ? 5 : -5;
const orV = (pick & 0) || 42;
const mm = new Map<number, string>();
for (let i = 0; i < 3; i++) mm.set(i * 2, `v${i}`);
let out = '';
for (let i = 0; i < 6; i++) {
  switch (i % 3) { case 0: out += 'a'; break; case 1: out += 'b'; break; default: out += `${i}`; }
}
console.log(pick, orV, mm.get(2), mm.get(3), `${pick}|${-pick}|${pick * 1.5}`, out, String(pick), [pick, 1.5].join());

// 10. while / do loops with manual counters and early exits
let i2 = 0, found = -1;
while (i2 < xs.length) { if (xs[i2] === 9) { found = i2; break; } i2++; }
let j2 = 10;
do { j2 -= 3; } while (j2 > 0);
let k2 = 0;
outer: for (let a2 = 0; a2 < 5; a2++) for (let b2 = 0; b2 < 5; b2++) { if (a2 * b2 > 6) break outer; k2 += a2 + b2; }
console.log(found, i2, j2, k2);

// 11. a counter compared against a double bound stays a double and stays exact
const lim = 2.5;
let c3 = 0;
for (let i = 0; i < lim; i++) c3 += i;
let c4 = 0;
for (let i = 0.5; i < 3; i++) c4 += i;
console.log(c3, c4);

// 12. ToInt32 of values far outside int32 (the long fast path below 2^63, fmod above)
const farVals = [2 ** 53 + 2, -(2 ** 53) - 2, 2 ** 62 + 2 ** 33 + 7 * 1024, -(2 ** 62 + 7 * 2 ** 31), 2 ** 63, -(2 ** 63), 2 ** 63 - 1024, -(2 ** 63) + 1024,
  2 ** 64 + 2 ** 32 * 3, 1e300, -1e19 - 4096, 4294967295.9, -4294967295.9, 2 ** 31 + 0.5, -(2 ** 31) - 1.5, 2 ** 32 - 0.25];
console.log(farVals.map(v => `${v | 0}/${v >>> 0}/${v >> 3}/${~v}`).join(' '));

// 13. squares: x ** 2 / Math.pow(x, 2) (a multiplication) next to other exponents
const sq = [3, -0, 0.1, 1e200, -1e-200, NaN, Infinity, -Infinity, 1.7976931348623157e308, 2 ** -537, 1.0000000000000002, 123456.789];
console.log(sq.map(v => `${v ** 2}|${Math.pow(v, 2)}|${Object.is(v ** 2, 0)}|${v ** 3}|${v ** 0.5}|${v ** -2}`).join(' '));
let dist = 0;
for (let i = 0; i < 10; i++) dist += (i * 0.37 - 1) ** 2 + Math.pow(i / 7, 2);
console.log(dist, (-2) ** 2, 2 ** 2, (0.1 + 0.2) ** 2);
console.log(sq.map(v => `${v ** 1}|${Object.is(v ** 1, -0)}|${v ** -1}|${Math.pow(v, 0.5)}|${Object.is((-v) ** 0.5, 0)}`).join(' '), (-0) ** 0.5, Object.is((-0) ** 0.5, 0), (-4) ** 0.5);
