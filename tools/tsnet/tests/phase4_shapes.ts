// tsnet phase 4 (Pummel Quest): shapes and classes — a class intersected with extra members keeps the object's
// identity (extras read / written on the instance), a type parameter intersected likewise, an interface value narrowed
// to a sub-interface whose extra members are then set (`spawn(o) as VP`), excess properties of a literal typed by an
// index-signature interface kept, destructuring members only some union constituents have, Object.create(C.prototype)
// clones, `{} as number`, typeof of a member through an assertion, overloaded interface methods, override return types.
class Entity { x = 1; y = 2; kind = 'thing'; constructor(public id: number) {} body() { return { x: this.x, y: this.y, w: 3 } as { x: number; y: number; w: number }; } }
class Enemy extends Entity { points = 50; bonkos: [number, number] = [1, 3]; }
class Projectile extends Entity { override body() { return { x: this.x - 1, y: this.y, w: 2 }; } }

const ko = (e: Entity & { points?: number; bonkos?: [number, number] }) => {
  const same = list.includes(e);
  return `${e.id} ${e.points ?? 0} ${e.bonkos ? e.bonkos[1] : '-'} ${same}`;
};
const list: Entity[] = [new Enemy(1), new Entity(2)];
console.log(ko(list[0]), ko(list[1]));
const tagged = list[1] as Entity & { _fuse?: boolean; restTime?: number };
tagged._fuse = true; tagged.restTime = 0.4;
console.log(tagged._fuse, tagged.restTime, (list[1] as Entity & { _fuse?: boolean })._fuse);
const p = new Projectile(3);
const box = p.body();
console.log(box.x, box.w, JSON.stringify(new Entity(4).body()));

function put<T extends { id: number }>(m: Map<number, T>, d: T): T {
  const old = m.get(d.id) as (T & { _demo?: boolean }) | undefined;
  if (old && (d as T & { _demo?: boolean })._demo) return old;
  m.set(d.id, d);
  return d;
}
const reg = new Map<number, { id: number; name: string }>();
const a = put(reg, { id: 1, name: 'a' });
const demo = { id: 1, name: 'demo', _demo: true };
console.log(put(reg, demo) === a, reg.get(1)!.name);

interface Particle { x: number; y: number; life: number }
interface VP extends Particle { k0: number; col2: number; alpha: number }
const pool: Particle[] = [];
function spawn(x: number): Particle { const q = pool.pop() ?? ({} as Particle); q.x = x; q.y = 0; q.life = 1; return q; }
function sp(x: number, k0?: number): VP { const v = spawn(x) as VP; v.k0 = k0 ?? 0; v.col2 = 7; v.alpha = 0.5; return v; }
const v1 = sp(5, 3);
console.log(v1.x, v1.k0, v1.col2, v1.alpha, JSON.stringify(Object.keys(v1).sort()));

interface SpawnOpts { air?: number; [k: string]: unknown }
const opts: SpawnOpts & { lane?: number } = { air: 20, value: 2, float: true };
const read = (o: SpawnOpts) => `${o.air} ${o.value} ${o.float} ${Object.keys(o).join('+')}`;
console.log(read(opts));

type Ev = { kind: string; amount: number } | { zone: string };
const on = (fn: (p: Ev) => void) => fn({ kind: 'bonko', amount: 3 } as Ev);
on(({ kind, amount }: any) => console.log('pickup', kind, amount));
const evs: Ev[] = [{ kind: 'k', amount: 1 }, { zone: 'z' }];
for (const ev of evs) { const { kind } = ev as { kind?: string }; console.log(kind ?? 'none'); }

class HF { k = 2; du = 1; constructor(public tag: string) {} shift(d: number): HF { const h = Object.create(HF.prototype) as HF; Object.assign(h, this); (h as { du: number }).du = this.du + d; return h; } }
const h1 = new HF('hat'), h2 = h1.shift(4);
console.log(h2 instanceof HF, h2.tag, h2.k, h2.du, h1.du);

void ({} as number);
console.log(typeof ({} as number), Number({} as number));

interface Hazard { hazard(): number }
const isHazard = (e: unknown): e is Entity & Hazard => !!e && typeof (e as Hazard).hazard === 'function';
class Rock extends Entity { hazard() { return 9; } }
const ents: Entity[] = [new Entity(1), new Rock(2)];
console.log(ents.map(e => isHazard(e) ? e.hazard() : 0).join(','));

type HeroLike = { on(k: 'tick', fn: (dt: number) => void): () => void; on(k: 'draw', fn: (g: string) => void): () => void };
class Hero { hooks: Record<string, Function[]> = { tick: [], draw: [] }; on(k: string, fn: Function) { this.hooks[k].push(fn); return () => {}; } }
const hero = new Hero() as unknown as HeroLike;
hero.on('tick', dt => console.log('tick', dt));
hero.on('draw', g => console.log('draw', g));
for (const f of (hero as unknown as Hero).hooks.tick) f(0.5);
for (const f of (hero as unknown as Hero).hooks.draw) f('g');

// a literal's member named `value` written through an interface (a three-style `{ value }` uniform kept in a field and
// shared): the explicit interface setter must not assign C#'s `value` parameter to itself
interface Slot { value: number; label?: string }
class Ctl2 { readonly time = { value: 0 }; readonly named: Slot = { value: 1, label: 'n' }; }
const ctl2 = new Ctl2();
const slots: Slot[] = [ctl2.time, ctl2.named];
for (const s of slots) s.value += 2;
const tv: { value: number } = ctl2.time;
tv.value = tv.value * 10;
console.log(ctl2.time.value, ctl2.named.value, slots[0] === ctl2.time, slots[0].value);
