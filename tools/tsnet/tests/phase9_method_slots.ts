// tsnet phase 9 (MALLEUS): replaceable methods across hierarchies.
// * a base class that only declares an optional method (`update?(dt): void;`) and subclasses that implement it: the
//   method read as a value (`e.update && …`) is the subclass's (JS finds it on the prototype), `e.dispose?.()` calls it
//   when there is one, and an instance may still replace it (`e.frame = dt => …`);
// * an abstract method that instances replace, overridden by a class expression;
// * a method replaced through a receiver typed by a type parameter (`withHaze<T extends Fire>(f: T)`: `f.update = …`);
// * a class method named like an interface method some code replaces, on a class that is not that interface, stays a
//   plain (generic) method.
class Entity {
  id: string;
  hits = 0;
  constructor(id: string) { this.id = id; }
  update?(dt: number): void;
  frame?(dt: number): void;
  dispose?(): void;
}
class Actor extends Entity {
  frame(dt: number) { this.hits += dt; }
  update(dt: number) { this.hits += dt * 10; }
}
class Villager extends Actor {
  override update(dt: number) { super.update(dt); this.hits += 1000; }
  dispose() { console.log('dispose', this.id); }
}
const ents: Entity[] = [new Entity('rock'), new Actor('a1'), new Villager('v1')];
for (const e of ents) {
  console.log(e.id, typeof e.update, typeof e.frame, !!e.dispose);
  if (e.update) e.update(1);
  if (e.frame) e.frame(2);
  e.dispose?.();
  console.log(e.id, e.hits);
}
// an instance replacing the method a subclass implements, then removing it
const a = ents[1];
a.frame = (dt: number) => { a.hits -= dt; };
a.frame(5);
console.log('replaced', a.hits);
a.frame = undefined;
console.log('after undefined', typeof a.frame);
// a plain Entity gets a frame function at run time
const r = ents[0];
r.frame = dt => { r.hits += dt * 3; };
r.frame(4);
console.log('rock', r.hits, typeof r.frame);
try { r.dispose!(); } catch (err) { console.log('error', (err as Error).constructor.name); }

// an abstract method that instances replace, implemented by a class expression
abstract class FxBase {
  n = 0;
  abstract update(dt: number): boolean;
}
class Fire extends FxBase {
  level = 1;
  update(dt: number): boolean { this.n += dt; return this.n < 3; }
}
const fxs: FxBase[] = [];
fxs.push(new (class extends FxBase { update() { this.n++; return false; } })());
fxs.push(new Fire());
function withHaze<T extends Fire>(f: T, tag: string): T {
  const up = f.update.bind(f);
  f.update = (dt: number) => { const ok = up(dt); console.log('haze', tag, f.n, ok); return ok; };
  return f;
}
fxs.push(withHaze(new Fire(), 'camp'));
for (let i = 0; i < 3; i++) for (const f of fxs) console.log(i, f.update(1), f.n);
const patchedFx = fxs[0];
patchedFx.update = () => true;
console.log(patchedFx.update(1), fxs[1].update(0));

// generic interface methods assigned functions (a callable rng) beside a class with the same method names
interface Rng {
  (): number;
  pick<T>(arr: readonly T[]): T;
  shuffle<T>(arr: T[]): T[];
}
function makeRng(seed: number): Rng {
  let a = seed >>> 0;
  const r = (() => { a = (a + 0x6d2b79f5) >>> 0; let t = a; t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; }) as Rng;
  r.pick = arr => arr[Math.min(arr.length - 1, Math.floor(r() * arr.length))];
  r.shuffle = arr => { for (let i = arr.length - 1; i > 0; i--) { const j = Math.floor(r() * (i + 1)); const t = arr[i]; arr[i] = arr[j]; arr[j] = t; } return arr; };
  return r;
}
class Gen {
  constructor(readonly r: Rng) {}
  pick<T>(arr: readonly T[]): T { return arr[Math.floor(this.r() * arr.length)]; }
  shuffle<T>(a: T[]): T[] { return this.r.shuffle(a); }
}
const rng = makeRng(42);
const names = ['ada', 'bea', 'cat', 'dan', 'eve'];
console.log(rng.pick(names), rng.pick([1, 2, 3]));
const same = rng.shuffle(names);
console.log(names.join(','), same === names);
const nums = [1, 2, 3, 4, 5, 6];
rng.shuffle(nums);
console.log(nums.join(','), nums.length);
const g = new Gen(makeRng(7));
console.log(g.pick(['x', 'y', 'z']), g.shuffle([10, 20, 30]).join(','));
