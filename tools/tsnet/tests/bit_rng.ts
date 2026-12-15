// xorshift / mulberry32 / LCG PRNGs
function xorshift32(seed: number) {
  let x = seed | 0 || 1;
  return () => { x ^= x << 13; x ^= x >>> 17; x ^= x << 5; return x >>> 0; };
}
function mulberry32(a: number) {
  return () => {
    a |= 0; a = (a + 0x6d2b79f5) | 0;
    let t = Math.imul(a ^ (a >>> 15), 1 | a);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}
function lcg(seed: number) {
  let s = seed >>> 0;
  return () => { s = (Math.imul(s, 1664525) + 1013904223) >>> 0; return s; };
}
function sfc32(a: number, b: number, c: number, d: number) {
  return () => {
    a >>>= 0; b >>>= 0; c >>>= 0; d >>>= 0;
    let t = (a + b) | 0;
    a = b ^ (b >>> 9); b = (c + (c << 3)) | 0; c = (c << 21) | (c >>> 11);
    d = (d + 1) | 0; t = (t + d) | 0; c = (c + t) | 0;
    return (t >>> 0) / 4294967296;
  };
}
const xs = xorshift32(12345), mb = mulberry32(42), lc = lcg(7), sf = sfc32(1, 2, 3, 4);
const a: string[] = [], b: string[] = [], c: string[] = [], d: string[] = [];
for (let i = 0; i < 8; i++) { a.push(String(xs())); b.push(mb().toFixed(8)); c.push(String(lc())); d.push(String(sf())); }
console.log(a.join(' ')); console.log(b.join(' ')); console.log(c.join(' ')); console.log(d.join(' '));
const r = mulberry32(99);
const hist = [0, 0, 0, 0, 0, 0];
for (let i = 0; i < 6000; i++) hist[Math.floor(r() * 6)]++;
console.log(hist.join(','));
const x2 = xorshift32(-1);
console.log(x2(), x2(), xorshift32(0)(), xorshift32(2 ** 32 + 5)());
const pick = mulberry32(5);
const deck = Array.from({ length: 10 }, (_, i) => i);
for (let i = deck.length - 1; i > 0; i--) { const j = Math.floor(pick() * (i + 1)); [deck[i], deck[j]] = [deck[j], deck[i]]; }
console.log(deck.join(' '));
