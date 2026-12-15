// bitset class over Uint32Array / number[]: set, clear, test, count, iterate, union/intersection
class BitSet {
  words: number[];
  constructor(public size: number) { this.words = new Array<number>(Math.ceil(size / 32)).fill(0); }
  set(i: number) { this.words[i >>> 5] |= 1 << (i & 31); return this; }
  clear(i: number) { this.words[i >>> 5] &= ~(1 << (i & 31)); return this; }
  has(i: number) { return (this.words[i >>> 5] & (1 << (i & 31))) !== 0; }
  count() { let c = 0; for (let w of this.words) { w >>>= 0; while (w) { w &= w - 1; c++; } } return c; }
  *[Symbol.iterator]() { for (let wi = 0; wi < this.words.length; wi++) { let w = this.words[wi] >>> 0; while (w) { const t = w & -w; yield wi * 32 + 31 - Math.clz32(t); w = (w ^ t) >>> 0; } } }
  or(o: BitSet) { const r = new BitSet(this.size); r.words = this.words.map((w, i) => w | o.words[i]); return r; }
  and(o: BitSet) { const r = new BitSet(this.size); r.words = this.words.map((w, i) => w & o.words[i]); return r; }
  toString() { return this.words.map(w => (w >>> 0).toString(16).padStart(8, '0')).join(':'); }
}
const a = new BitSet(100), b = new BitSet(100);
for (const i of [0, 1, 31, 32, 33, 63, 64, 99]) a.set(i);
for (let i = 0; i < 100; i += 7) b.set(i);
console.log(String(a), a.count(), [...a].join(), a.has(31), a.has(30));
console.log(String(b), b.count(), [...b].join());
console.log([...a.or(b)].length, [...a.and(b)].join(), a.clear(31).clear(0).has(31), a.count(), String(a));
const sieve = new BitSet(200);
for (let i = 2; i < 200; i++) sieve.set(i);
for (let i = 2; i * i < 200; i++) if (sieve.has(i)) for (let j = i * i; j < 200; j += i) sieve.clear(j);
console.log(sieve.count(), [...sieve].slice(-10).join());
