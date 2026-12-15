// tsnet phase 3: smaller gaps real games hit — read-modify-write on `Record<string, any>` members, a generic
// `safe<T>(fn: () => T)` instantiated with void, and `Math.random = seeded` (and restoring the original)
const d: Record<string, any> = { sub: 0, s: '4' };
d.sub++; ++d.sub; d.s++; d.n ??= 5; d.n += 2; d.m ||= 'x';
const k = 'sub';
d[k]++; d[k] *= 3;
console.log(d.sub, d.s, d.n, d.m, d[k]--, d.sub, JSON.stringify(d));

function safe<T>(fn: () => T, fallback: T): T { try { return fn(); } catch { return fallback; } }
let n = 0;
const api = { reset(): void { n++; }, boom(): void { throw new Error('x'); } };
console.log(safe(() => api.reset(), undefined), n, safe(() => api.boom(), undefined), safe(() => 3, 0));
const r = safe(() => { api.reset(); }, undefined);
console.log(r, n);

function mulberry32(a: number) {
  return () => { a |= 0; a = (a + 0x6d2b79f5) | 0; let t = Math.imul(a ^ (a >>> 15), 1 | a); t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t; return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
}
const orig = Math.random;
Math.random = mulberry32(42);
const seq = [Math.random(), Math.random(), Math.random()].map(x => x.toFixed(6)).join(' ');
const pick = ['a', 'b', 'c'][Math.floor(Math.random() * 3)];
Math.random = orig;
const back = Math.random();
console.log(seq, pick, Math.random === orig, back >= 0 && back < 1);

// Map / Set keyed by a nullable string (a `null` entry in an id table)
const IDS: (string | null)[] = [null, 'cliff', 'cave'];
const INDEX = new Map(IDS.map((g, i) => [g, i]));
console.log(INDEX.get(null), INDEX.get('cave'), INDEX.has(null), INDEX.size, [...INDEX.values()].join(','));
const seen = new Set<string | null>([null, 'a', null]);
seen.delete('a');
console.log(seen.size, seen.has(null), seen.has('a'));

// members an object literal leaves out are undefined (numbers: NaN-like, `??=` assigns them)
interface Colony { rec: number; collapseAfter: number; lastRec: Record<string, number>; name?: string }
const mem: Record<string, any> = {};
const col = (mem.colony ??= {}) as Colony;
col.rec ??= 70; col.collapseAfter ??= 0; col.lastRec ??= {};
const partial = { lastRec: {} } as Colony;
console.log(col.rec, col.collapseAfter, partial.rec === undefined, partial.rec ?? -1, isNaN(partial.rec), partial.rec < 70);
