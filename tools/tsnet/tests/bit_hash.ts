// hashing loops: FNV-1a, djb2, murmur-ish mixing, Math.imul
function fnv1a(s: string): number {
  let h = 0x811c9dc5;
  for (let i = 0; i < s.length; i++) { h ^= s.charCodeAt(i); h = Math.imul(h, 0x01000193); }
  return h >>> 0;
}
function djb2(s: string): number {
  let h = 5381;
  for (let i = 0; i < s.length; i++) h = ((h << 5) + h + s.charCodeAt(i)) | 0;
  return h;
}
function djb2NoWrap(s: string): number {
  let h = 5381;
  for (let i = 0; i < s.length; i++) h = (h * 33 + s.charCodeAt(i)) % 4294967296;
  return h;
}
function mix(h: number): number {
  h ^= h >>> 16; h = Math.imul(h, 0x85ebca6b);
  h ^= h >>> 13; h = Math.imul(h, 0xc2b2ae35);
  h ^= h >>> 16;
  return h >>> 0;
}
function javaHash(s: string): number {
  let h = 0;
  for (const c of s) h = (31 * h + c.charCodeAt(0)) | 0;
  return h;
}
const words = ['', 'a', 'ab', 'hello', 'Hello, World!', 'the quick brown fox jumps over the lazy dog', 'ümlaut', '日本語', '😀 emoji'];
for (const w of words) console.log(JSON.stringify(w), fnv1a(w), djb2(w), djb2NoWrap(w), javaHash(w), mix(fnv1a(w)).toString(16));
let acc = 0;
for (let i = 0; i < 1000; i++) acc = (acc + mix(i)) | 0;
console.log('acc', acc, acc >>> 0);
let combined = 17;
for (let i = 0; i < 50; i++) combined = (combined * 31 + i * 7919) | 0;
console.log('combined', combined);
let big = 0;
for (let i = 0; i < 40; i++) big = (big * 31 + i) >>> 0;
console.log('big', big, (big * 31) % 2 ** 32);
