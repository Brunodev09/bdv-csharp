// tsnet phase 8 (Fold of the Lamb's followers): an object of a base shape seen as an extended shape (`f as Fol`, Fol extends
// FollowerData) whose extra members are filled with `??=` defaults — `g.elderDay ??= null` must leave null (not NaN: a
// follower then counted as an elder), and the object keeps only the members it was given or assigned (JSON, keys).
interface FollowerData { id: number; name: string; age: number; flags: Record<string, any>; home: number | null }
interface Fol extends FollowerData {
  elderDay: number | null; sleeping: boolean; joinedDay: number; workBuff: { mul: number; until: number } | null;
  diedT?: number; corpse?: boolean; conds: string[];
}
function normalize(f: FollowerData): Fol {
  const g = f as Fol;
  g.flags ??= {}; g.home ??= null;
  g.joinedDay ??= 1; g.elderDay ??= null; g.sleeping ??= false; g.workBuff ??= null; g.conds ??= [];
  return g;
}
const isElder = (f: Fol) => f.elderDay !== null;
// a dynamic literal (`{ … } as any`)
const a = normalize({ id: 1, name: 'a', age: 25, flags: {}, home: null } as any);
console.log('any', a.elderDay, isElder(a), a.workBuff, JSON.stringify(a), Object.keys(a).join(','));
a.elderDay = 3;
console.log('set', a.elderDay, isElder(a), JSON.stringify(a));
// a typed literal of the base shape
const base: FollowerData = { id: 2, name: 'b', age: 30, flags: { x: 1 }, home: 4 };
const b = normalize(base);
console.log('typed', b.elderDay, isElder(b), b.home, JSON.stringify(b), Object.keys(b).length, (base as any).elderDay === null);
// parsed JSON (a save) normalised
const c = normalize(JSON.parse('{"id":3,"name":"c","age":40,"flags":{},"home":null,"elderDay":2}'));
console.log('json', c.elderDay, isElder(c), c.sleeping, JSON.stringify(c));
// a dead record built on a follower: the extra members appear only when set
const list: Fol[] = [a, b];
const rec = list[0];
rec.diedT = 1.5; rec.corpse = true;
console.log('dead', JSON.stringify(rec), JSON.stringify(list[1]));
