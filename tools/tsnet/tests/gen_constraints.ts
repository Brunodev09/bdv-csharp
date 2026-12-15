// generic constraints: extends with methods, keyof constraints, conditional-ish overload selection at runtime
interface HasLen { length: number }
const longest = <T extends HasLen>(...xs: T[]): T | undefined => xs.reduce<T | undefined>((a, b) => (a === undefined || b.length > a.length ? b : a), undefined);
console.log(longest('a', 'abc', 'ab'), JSON.stringify(longest([1], [1, 2, 3], [])), longest<string>());
interface Scorable { score(): number }
class Team implements Scorable { constructor(public n: string, private pts: number[]) {} score() { return this.pts.reduce((a, b) => a + b, 0); } }
class Solo implements Scorable { constructor(public n: string, private s: number) {} score() { return this.s * 1.5; } }
function rank<T extends Scorable & { n: string }>(xs: T[]): string { return xs.slice().sort((a, b) => b.score() - a.score()).map(x => `${x.n}=${x.score()}`).join(' '); }
console.log(rank<Team | Solo>([new Team('red', [3, 4]), new Solo('ann', 5), new Team('blue', [9]), new Solo('bob', 6)]));
function setField<T, K extends keyof T>(o: T, k: K, v: T[K]): T { o[k] = v; return o; }
const cfg = { w: 1, name: 'x', on: false };
setField(cfg, 'w', 42); setField(cfg, 'on', true); setField(cfg, 'name', 'y');
console.log(JSON.stringify(cfg));
function sumBy<T, K extends { [P in keyof T]: T[P] extends number ? P : never }[keyof T]>(xs: T[], k: K): number { return xs.reduce((s, x) => s + (x[k] as unknown as number), 0); }
const rows = [{ a: 1, b: 'q', c: 2.5 }, { a: 10, b: 'r', c: -1 }];
console.log(sumBy(rows, 'a'), sumBy(rows, 'c'));
class Registry<T extends { id: string }> {
  private items = new Map<string, T>();
  register(...xs: T[]) { for (const x of xs) { if (this.items.has(x.id)) throw new Error('dup ' + x.id); this.items.set(x.id, x); } return this; }
  get<U extends T>(id: string, guard: (t: T) => t is U): U | undefined { const t = this.items.get(id); return t && guard(t) ? t : undefined; }
}
type Weapon = { id: string; kind: 'weapon'; dmg: number }; type Armor = { id: string; kind: 'armor'; def: number };
const reg = new Registry<Weapon | Armor>().register({ id: 'sw', kind: 'weapon', dmg: 7 }, { id: 'pl', kind: 'armor', def: 3 });
const isWeapon = (t: Weapon | Armor): t is Weapon => t.kind === 'weapon';
console.log(reg.get('sw', isWeapon)?.dmg, reg.get('pl', isWeapon)?.dmg ?? 'not a weapon');
try { reg.register({ id: 'sw', kind: 'armor', def: 1 }); } catch (e) { console.log((e as Error).message); }
