// tsnet phase 4 (Pummel Quest): instances replacing class methods — an own function shadows the prototype's method
// (`e.draw = function (g) {…}`, `d.update = (dt) => {…}`, `run.stat = …`), `delete` brings the method back, overrides in
// subclasses keep dispatching through the replacement, `super.m()` reaches the prototype, `this` inside a function
// expression assigned to a member is the receiver, and the method read as a value is the current one.
class Entity {
  name: string;
  hits = 0;
  constructor(name: string) { this.name = name; }
  update(dt: number) { this.hits += dt; }
  draw(tag: string): string { return `${this.name}:${tag}`; }
}
class Enemy extends Entity {
  shield = true;
  override update(dt: number) { super.update(dt * 2); }
  override draw(tag: string): string { return 'enemy ' + super.draw(tag); }
  guard(power: number): string { return this.shield && power < 3 ? 'blocked' : 'none'; }
}
class Boss extends Enemy {
  override guard(power: number): string { return power < 5 ? 'armour' : super.guard(power); }
}

const e = new Enemy('orc'), b = new Boss('cyclops'), plain = new Entity('rock');
console.log(e.draw('a'), b.draw('b'), plain.draw('c'));

// replace draw on one instance (a hallucination overlay) — other instances keep the class method
const self = { t: 7 };
(e as Entity & { draw: (tag: string) => string }).draw = function (tag: string) { return `ghost(${tag},${self.t})`; };
console.log(e.draw('x'), b.draw('y'));
delete (e as unknown as { draw?: unknown }).draw;
console.log(e.draw('z'));

// wrap update through the previous implementation (bound as a value)
const ou = b.update.bind(b);
let boomed = 0;
b.update = (dt: number) => { ou(dt); if (b.hits > 5) boomed++; };
for (let i = 0; i < 4; i++) b.update(1);
console.log(b.hits, boomed);

// a guard patched on an Entity-typed value that is really an Enemy subclass (the method exists only below Entity)
type Guarded = Entity & { guard?: (p: number) => string; __wrapped?: boolean };
function wrap(target: Entity) {
  const g = target as Guarded;
  if (typeof g.guard !== 'function' || g.__wrapped) return false;
  const g0 = g.guard;
  g.guard = function (this: Guarded, p: number) {
    const r = g0.call(this, p);
    return r !== 'none' && p >= 2 ? 'broken(' + r + ',' + this.name + ')' : r;
  };
  g.__wrapped = true;
  return true;
}
console.log(wrap(plain), wrap(e), wrap(b), wrap(b));
console.log(e.guard(1), e.guard(2), b.guard(2), b.guard(6), typeof (plain as Guarded).guard);

// a counter replaced on the object that owns it (observing calls), the original kept as a bound value
class Run { stats: Record<string, number> = {}; stat(k: string, n = 1) { this.stats[k] = (this.stats[k] ?? 0) + n; } }
const run = new Run();
const raw = run.stat.bind(run);
const seen: string[] = [];
run.stat = (k: string, n = 1) => { raw(k, n); seen.push(k); };
run.stat('kill'); run.stat('kill', 2); run.stat('jump');
console.log(JSON.stringify(run.stats), seen.join(','));
