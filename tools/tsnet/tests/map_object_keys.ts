// objects, arrays, functions and class instances as Map/Set keys; identity semantics; deleting by reference
class Tile { constructor(public x: number, public y: number) {} }
const t1 = new Tile(0, 0), t2 = new Tile(0, 0);
const occupancy = new Map<Tile, string>([[t1, 'hero'], [t2, 'orc']]);
console.log(occupancy.size, occupancy.get(t1), occupancy.get(t2), occupancy.get(new Tile(0, 0)));
const fnKey = () => 1, fnKey2 = () => 1;
const handlers = new Map<() => number, string>([[fnKey, 'first'], [fnKey2, 'second']]);
console.log(handlers.size, handlers.get(fnKey), handlers.has(() => 1));
const arrKey = [1, 2];
const s = new Set<unknown>([arrKey, [1, 2], arrKey, t1, t1, fnKey]);
console.log(s.size, s.has(arrKey), s.has([1, 2]));
s.delete(arrKey);
console.log(s.size, [...s].map(v => (Array.isArray(v) ? 'arr' : v instanceof Tile ? 'tile' : typeof v)).join());
const visits = new Map<object, number>();
const objs = [{}, {}, {}];
for (let i = 0; i < 10; i++) { const o = objs[(i * 7) % 3]; visits.set(o, (visits.get(o) ?? 0) + 1); }
console.log(objs.map(o => visits.get(o)).join(), visits.size);
const parent = new Map<Tile, Tile | null>([[t1, null], [t2, t1]]);
const chain: string[] = [];
for (let cur: Tile | null | undefined = t2; cur; cur = parent.get(cur)) chain.push(cur === t1 ? 't1' : 't2');
console.log(chain.join('->'));
