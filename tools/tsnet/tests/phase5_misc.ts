// tsnet phase 5 (Fold of the Lamb, Dive or Die): smaller gaps — a member holding a built-in function (`rr = Math.abs;
// this.rr(x)`), a self-referential interface member (`fork(): Rng`), class getters read dynamically, defineProperty /
// getOwnPropertyDescriptor through a typed view, `new` of a dynamic constructor variable, calling a value of a type
// parameter constrained to a function type (`once`), `a?.m?.()` with a missing receiver, `taken: Iterable<string> =
// []`, an async callback into a rest-typed registry with a defaulted parameter, a union of classes passed to a generic
// method constrained to their base class, a `declare` field narrowing a base field, a never-narrowed variable.
class Bed { protected rr = Math.abs; r(a: number) { return this.rr(a) + 1; } }
console.log(new Bed().r(-4));
interface Rng { seed: number; next(): number; fork(salt?: number | string): Rng }
function mk(seed: number): Rng { let s = seed; return { seed, next: () => (s = (s * 16807) % 2147483647) / 2147483647, fork: salt => mk(seed + String(salt ?? '').length + 1) }; }
const r1 = mk(7).fork('decor');
console.log(r1.seed, r1.fork().seed, typeof r1.next());
class Scene { private w = { field: 'F' }; get field() { return this.w.field; } set label(v: string) { this.w.field = v; } }
const sc = new Scene() as any;
console.log(sc.field, 'field' in sc, Object.keys(sc).join(','));
sc.label = 'G';
console.log(sc.field);
interface Editor { field: string }
const ed = sc as unknown as Editor;
console.log(ed.field);
type Spec = { name: string; acts?: () => string[] };
const spec: Spec = { name: 'shrine', acts: () => ['pray'] };
const def = spec as unknown as { name: string; interact: string[] };
Object.defineProperty(def, 'interact', { configurable: true, enumerable: true, get: () => spec.acts!() });
const desc = Object.getOwnPropertyDescriptor(def, 'interact');
console.log(def.interact.join(','), typeof desc?.get, (spec as any).interact?.length);
class Ctx { constructor(public o: { rate?: number }) {} }
function make() { const AC = (globalThis as any).NoSuchCtor || Ctx; return new AC({ rate: 3 }); }
console.log(make().o.rate);
function once<T extends (...a: any[]) => any>(fn: T): T { let busy = false; return (async (...a: any[]) => { if (busy) return; busy = true; try { return await fn(...a); } finally { busy = false; } }) as any; }
const o1 = once(async (x: number) => { console.log('once', x); });
void o1(4); void o1(5);
interface View { play?(n: string, o?: { loop?: boolean }): void }
class Creature { view: View | null = null; die() { this.view?.play?.('death'); return 'died'; } }
const cr = new Creature(); console.log(cr.die()); cr.view = { play: (n, o) => console.log('play', n, !!o) }; cr.die();
function randomName(taken: Iterable<string> = [], form?: string) { const used = new Set(taken); return used.size + ':' + (form ?? '-'); }
console.log(randomName(), randomName(['a', 'b']), randomName(new Set(['c']), 'x'));
type Fn = (...args: any[]) => any;
const impl = new Map<string, Fn>();
const actions = { register(n: string, f: Fn) { impl.set(n, f); }, call(n: string, ...a: any[]) { return impl.get(n)!(...a); } };
actions.register('quick', async (args: any = {}) => { await null; return 'room=' + (args.room ?? 'none') + ' level=' + (args.level ?? 1); });
(actions.call('quick', { room: 'combat' }) as Promise<string>).then(v => console.log(v));
(actions.call('quick') as Promise<string>).then(v => console.log(v));
class Entity { tags = new Set<string>(); setPos(x: number) { return x; } }
class Kamikaze extends Entity { boom = 1; }
class Exploder extends Entity { bang = 2; }
class Kit { minions = new Set<Entity>(); addMinion<T extends Entity>(e: T): T { this.minions.add(e); e.tags.add('minion'); return e; } }
const kit = new Kit();
for (const what of ['jellies', 'other']) { const e = kit.addMinion(what === 'jellies' ? new Exploder() : new Kamikaze()); e.setPos(1); }
console.log(kit.minions.size, [...kit.minions].map(e => [...e.tags].join('')).join(','));
class Mob { view: { play(n: string): string } | null = null; }
class Boon extends Mob { declare view: { play(n: string): string; rig: string }; constructor() { super(); this.view = { play: n => n + '!', rig: 'R' }; } }
const bo = new Boon(); console.log(bo.view.rig, bo.view.play('hi'), (bo as Mob).view?.play('m'));
function hex(col: number) { return typeof col === 'number' ? '#' + col.toString(16).padStart(6, '0') : col; }
console.log(hex(0xff0000));
