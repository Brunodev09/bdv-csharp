// Allocation-avoiding rewrites (tsnet: `xs.map(f).filter(Boolean)` runs as one pass; an arrow callback of a built-in
// that only reads `this` is cached per instance instead of allocated per call) — results, call order and effects
// must stay exactly JS's.

// 1. map + filter(Boolean): every falsy value is dropped, callbacks run once per element in order
const log: string[] = [];
const vals = [3, 0, -1, NaN, 7, 2];
const keptNums = vals.map((v, i) => { log.push(`m${i}`); return v * 2; }).filter(Boolean);
const keptStrs = ['a', '', 'bb', ''].map(s => s.toUpperCase()).filter(Boolean);
const keptObjs = [1, 2, 3, 4].map(n => (n % 2 ? { n } : null)).filter(Boolean);
const keptMaybe = [1, 2, 3].map((n, i, arr) => (i < arr.length - 1 ? `${n}/${arr.length}` : undefined)).filter(Boolean);
console.log(keptNums.join(), keptStrs.join(), keptObjs.map(o => o!.n).join(), keptMaybe.join(), log.join(''));
// the callback grows the source: map visits only the original length
const grow = [1, 2, 3];
const g2 = grow.map(x => { if (grow.length < 6) grow.push(x * 10); return x; }).filter(Boolean);
console.log(g2.join(), grow.join());
// the callback shrinks the source
const shrink = [5, 6, 7, 8];
const s2 = shrink.map(x => { shrink.pop(); return x; }).filter(Boolean);
console.log(s2.join(), shrink.join());
// the result is a fresh array
const base = [1, 2];
const fresh = base.map(x => x).filter(Boolean);
fresh.push(9);
console.log(base.join(), fresh.join(), fresh !== base);
// a throwing callback: effects before the throw happen, nothing after
const seen: number[] = [];
try { [1, 2, 3].map(x => { seen.push(x); if (x === 2) throw new Error('stop'); return x; }).filter(Boolean); } catch (e) { console.log('caught', (e as Error).message, seen.join()); }

// 2. cached `this` callbacks: each instance sees its own fields, current values, nested arrows
class Registry {
  items = new Map<number, string>();
  prefix = '';
  hits = 0;
  constructor(public name: string) {}
  lookup(ids: number[]) { return ids.map(id => this.items.get(id)!).filter(Boolean); }
  labels(ids: number[]) { return ids.map(id => this.prefix + (this.items.get(id) ?? '?')); }
  count(ids: number[]) { return ids.filter(id => { this.hits++; return this.items.has(id); }).length; }
  nested(ids: number[]) { return ids.map(id => [1, 2].map(k => `${this.name}${id * k}`).join('+')).join(' '); }
  withLocal(ids: number[], extra: number) { return ids.map(id => (this.items.get(id) ?? '') + extra).join(); }   // captures a parameter
  withShorthand(ids: number[]) { const tag = this.name; return ids.map(id => ({ tag, id, has: this.items.has(id) })).map(o => `${o.tag}${o.id}${o.has}`).join(); }
  get firstTwo() { return [0, 1].map(i => this.items.get(i) ?? '-').join('|'); }
}
const r1 = new Registry('A'), r2 = new Registry('B');
r1.items.set(1, 'one').set(2, 'two'); r2.items.set(2, 'deux').set(3, 'trois');
console.log(r1.lookup([1, 2, 3]).join(), r2.lookup([1, 2, 3]).join(), r1.lookup([3]).length);
r1.prefix = '>'; console.log(r1.labels([1, 9]).join(), r2.labels([2]).join());
r1.prefix = '<'; r1.items.set(9, 'nine'); console.log(r1.labels([1, 9]).join());
console.log(r1.count([1, 2, 3, 4]), r1.hits, r2.count([3]), r2.hits);
console.log(r1.nested([1, 2]), r2.nested([3]));
console.log(r1.withLocal([1, 2], 5), r1.withLocal([1], 6), r1.withShorthand([1, 4]), r2.withShorthand([3]));
r1.items.set(0, 'zero'); console.log(r1.firstTwo, r2.firstTwo);
// subclass instances use the base method's cache per instance
class Sub extends Registry { constructor() { super('S'); this.items.set(1, 'uno'); } }
const sb = new Sub();
console.log(sb.lookup([1, 2]).join(), r1.lookup([1]).join());
// module-level state read by a cached callback is read at call time
let scale = 2;
class Scaler { base = 10; run(xs: number[]) { return xs.map(x => x * scale + this.base).join(); } }
const sc = new Scaler();
console.log(sc.run([1, 2])); scale = 3; sc.base = 0; console.log(sc.run([1, 2]));
