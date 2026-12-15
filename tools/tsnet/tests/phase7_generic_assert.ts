// tsnet phase 7 (Dive or Die's building data): an assertion to a type parameter — `return d as T` where d is a plain object
// (saved data) and T is an interface, a class or a record at the call sites. JS never fails an `as`: the very object comes
// back, so writes through the result reach the stored data (no copy); a T's value asserted to another type likewise.
interface LightData { genDay: number; cands: string[]; progress: Record<string, number>; successes: number }
interface TankData { level: number; label: string }
class Crate { kind = 'crate'; count = 1; describe() { return `${this.kind}×${this.count}`; } }

const store: Record<string, Record<string, any>> = {};
function bdata<T extends Record<string, any>>(id: string, init: () => T): T {
  const d = (store[id] ??= {}) as Partial<T>;
  const def = init();
  for (const k of Object.keys(def)) if ((d as any)[k] === undefined) (d as any)[k] = (def as any)[k];
  return d as T;
}
const light = () => bdata<LightData>('lighthouse', () => ({ genDay: 0, cands: [], progress: {}, successes: 0 }));
light().genDay = 7;
light().successes++;
light().cands.push('ada');
light().progress['north'] = 2;
console.log('light', light().genDay, light().successes, light().cands.join(','), light().progress['north'], JSON.stringify(store['lighthouse']));
const tank = () => bdata<TankData>('tank', () => ({ level: 1, label: 'small' }));
tank().level += 2;
console.log('tank', tank().level, tank().label, JSON.stringify(store['tank']));
// a record T (of any values: the stored record itself)
const counts = bdata<Record<string, any>>('counts', () => ({ a: 1 }));
counts['b'] = 5;
console.log('counts', JSON.stringify(store['counts']), counts['a'] + counts['b']);

// a class T: a real instance passes as itself
function pick<T>(xs: unknown[], i: number): T { return xs[i] as T; }
const c = new Crate();
const got = pick<Crate>([c], 0);
got.count = 3;
console.log('class', got === c, c.describe());
// a generic identity over a dynamic value seen as an interface (read; a plain `any` literal asserted to a data shape is copied
// into its class like a non-generic assertion: tools/tsnet's documented literal-class deviation)
function asShape<T>(v: unknown): T { return v as T; }
const raw: any = { level: 4, label: 'big' };
const shape = asShape<TankData>(raw);
console.log('shape', shape.level, shape.label, asShape<TankData>(raw) === shape);
// a T's value asserted to a concrete type
function first<T>(xs: T[]): TankData { return xs[0] as unknown as TankData; }
const fr = first([{ level: 2, label: 'x' } as object]);
console.log('first', fr.level, fr.label);
// numbers and strings through a type parameter
function cast<T>(v: unknown): T { return v as T; }
console.log('prims', cast<number>(3) + 1, cast<string>('a') + 'b', cast<boolean>(true));
// saved data parsed back (dynamic arrays inside): writes through the shape's arrays reach the stored object
store['lighthouse'] = JSON.parse('{"genDay":3,"cands":["bo"],"progress":{"east":1},"successes":1}');
light().cands.push('cy');
light().cands[0] = 'bo2';
light().progress['east']++;
console.log('loaded', light().cands.length, light().cands.join(','), light().progress['east'], JSON.stringify(store['lighthouse']));
