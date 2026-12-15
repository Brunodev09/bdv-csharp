// tsnet phase 8 (Netherreign's save → load, the patterns of its src/game/save.ts): `v instanceof Map` / `Set` / `Array` on an `unknown` value narrows it to Map<any, any>
// (Set<any>, any[]), but the object is whatever map the program made — a Map<string, Status>, a Set<number>, a number[].
// JS has one Map type: the narrowed value is that very object (reads, writes, iteration, identity), never a failed cast.
interface Status { id: string; hours: number }
class Entity {
  id = 7;
  name = 'Ada';
  statuses = new Map<string, Status>([['dazed', { id: 'dazed', hours: 2 }]]);
  counts = new Map<number, number>([[1, 10], [2, 20]]);
  tags = new Set<string>(['a', 'b']);
  ids = new Set<number>([3, 4]);
  xs: number[] = [1.5, 2.5];
  names: string[] = ['x', 'y'];
  pos = new Float32Array([0.5, 1]);
  task: string | null = 'walk';
}

const TRANSIENT = new Set(['task']);
function plain(o: object): Record<string, unknown> {
  const out: Record<string, unknown> = {};
  for (const [k, v] of Object.entries(o)) {
    if (TRANSIENT.has(k)) continue;
    if (v instanceof Map) out[k] = { __map: [...v.entries()] };
    else if (v instanceof Set) out[k] = { __set: [...v] };
    else if (v instanceof Float32Array) out[k] = { __f32: [...v] };
    else if (Array.isArray(v)) out[k] = { __arr: v.slice() };
    else out[k] = v;
  }
  return out;
}
const e = new Entity();
console.log('plain', JSON.stringify(plain(e)));

// the narrowed value is the object itself: members, writes and identity (keys / values of the map's own types)
function touch(v: unknown, key: unknown, val: unknown): string {
  if (v instanceof Map) {
    const before = v.size;
    v.set(key, val);
    const keys = [...v.keys()].map(String).join(',');
    let n = 0; v.forEach(() => n++);
    const had = v.has(key), got = v.get(key) === val;
    v.delete('nope');
    return `map ${before}→${v.size} ${keys} ${n} has=${had} ${got}`;
  }
  if (v instanceof Set) { v.add(key); v.delete('nope'); return `set ${v.size} ${[...v.values()].join(',')} ${v.has(key)}`; }
  if (v instanceof Array) return `array ${v.length} ${v.join(',')}`;
  return 'other ' + typeof v;
}
const extra: Status = { id: 'extra', hours: 1 };
console.log(touch(e.statuses, 'extra', extra), e.statuses.size, e.statuses.get('extra') === extra);
console.log(touch(e.counts, 3, 30), e.counts.size, e.counts.get(3));
console.log(touch(e.tags, 'z', 0), e.tags.has('z'));
console.log(touch(e.ids, 5, 0), e.ids.size, e.ids.has(5));
console.log(touch(e.xs, 0, 9), touch(e.names, 0, 'w'));
console.log(touch(e.pos, 0, 0), touch(5, 0, 0), touch(null, 0, 0));
// a Map asserted from a dynamic value (`(o as any).statuses as Map<string, Status>`): writes reach the object too
const dyn: any = e;
(dyn.statuses as Map<string, Status>).set('late', { id: 'late', hours: 3 });
(dyn.tags as Set<string>).delete('a');
console.log('asserted', e.statuses.size, e.statuses.get('late')?.hours, e.tags.has('a'), (dyn.statuses as Map<string, Status>).get('late')?.id);

// identity survives the narrowing (a cache keyed by the map)
const seen = new Set<unknown>();
function remember(v: unknown) { if (v instanceof Map) seen.add(v); }
remember(e.statuses); remember(e.counts);
console.log('identity', seen.has(e.statuses), seen.has(e.counts), seen.size);

// revive (Netherreign's load): saved entries written back into a fresh instance through `target as Record<string, unknown>`
// (a type parameter's value), a `new Map(entries)` landing in a typed Map field, a Float32Array in a typed array field
function revive<T extends object>(target: T, data: Record<string, unknown>): T {
  for (const [k, v] of Object.entries(data)) {
    if (v && typeof v === 'object' && '__map' in (v as object)) (target as Record<string, unknown>)[k] = new Map((v as { __map: [unknown, unknown][] }).__map);
    else if (v && typeof v === 'object' && '__set' in (v as object)) (target as Record<string, unknown>)[k] = new Set((v as { __set: unknown[] }).__set);
    else if (v && typeof v === 'object' && '__f32' in (v as object)) (target as Record<string, unknown>)[k] = new Float32Array((v as { __f32: number[] }).__f32);
    else if (v && typeof v === 'object' && '__arr' in (v as object)) (target as Record<string, unknown>)[k] = (v as { __arr: unknown[] }).__arr;
    else (target as Record<string, unknown>)[k] = v;
  }
  return target;
}
const saved = JSON.parse(JSON.stringify(plain(e))) as Record<string, unknown>;
const fresh = revive(new Entity(), saved);
console.log('revive', fresh.statuses instanceof Map, fresh.statuses.size, JSON.stringify([...fresh.statuses.keys()]), fresh.statuses.get('dazed')?.hours, fresh.name, fresh.id + 1);
console.log('revive', [...fresh.counts.keys()].map(k => k + 1).join(','), fresh.counts.get(2), fresh.tags.has('z'), fresh.ids.has(3), fresh.xs.length, fresh.pos[0] + fresh.pos[1], fresh.task);
fresh.statuses.set('new', { id: 'new', hours: 1 });
fresh.counts.set(5, 50);
console.log('revive', fresh.statuses.size, fresh.counts.get(5), JSON.stringify(plain(fresh)).length);

// the same object read back through the assertion (a T's value, a dynamic one): writes made through it are seen
function field<T extends object>(t: T, k: string): unknown { return (t as Record<string, unknown>)[k]; }
const fe = new Entity();
const feAny: unknown = fe;
console.log('record view', field(fe, 'name'), (feAny as Record<string, unknown>)['name']);
(feAny as Record<string, unknown>)['name'] = 'Bo';
(fe as unknown as Record<string, number>)['id'] = 9;
console.log('record view', field(fe, 'name'), (feAny as Record<string, unknown>)['name'], fe.name, fe.id, (feAny as Record<string, number>)['id'] + 1, field(fe, 'missing'));

// typed arrays filled from loaded data (`t.terrain.set(d.tiles.terrain)`, d: any): a JS array, a typed array, an offset
const tiles = { terrain: new Uint8Array(4), height: new Float32Array(3) };
const d: any = JSON.parse(JSON.stringify({ terrain: [1, 2, 300, 4], height: [0.5, 1.5] }));
tiles.terrain.set(d.terrain);
tiles.height.set(d.height, 1);
const td: any = new Uint8Array([9, 8]);
tiles.terrain.set(td, 2);
console.log('typed', [...tiles.terrain].join(','), [...tiles.height].join(','));
try { tiles.terrain.set(d.terrain, 1); } catch (err) { console.log('typed', (err as Error).name, (err as Error).message); }

// loaded log entries pushed into a typed array: an interface holding a union of object shapes (EntityRef)
type Ref = { t: 'char'; id: number } | { t: 'obj'; id: number } | { t: 'tile'; tx: number; ty: number };
interface LogEntry { text: string; at: number; refs: Ref[] }
const logs: LogEntry[] = [{ text: 'a', at: 1, refs: [{ t: 'char', id: 3 }] }];
const loaded: any = JSON.parse(JSON.stringify({ logs: [{ text: 'b', at: 2, refs: [{ t: 'obj', id: 4 }, { t: 'tile', tx: 1, ty: 2 }] }] }));
for (const l of loaded.logs ?? []) logs.push(l);
const r1 = logs[1].refs[0], r2 = logs[1].refs[1];
console.log('logs', logs.length, logs[1].text, logs[1].at + 1, r1.t, r1.t === 'obj' ? r1.id : -1, r2.t === 'tile' ? r2.tx + r2.ty : -1);
const one: Ref = loaded.logs[0].refs[0];
console.log('ref', one.t, one.t !== 'tile' ? one.id : 0, JSON.stringify(logs[1]));
// an object whose discriminant names no constituent (data from a newer save): the object itself, as JS
const odd: Ref = JSON.parse('{"t":"ghost","id":5}');
const oddLogs: LogEntry[] = [];
oddLogs.push(JSON.parse('{"text":"c","at":3,"refs":[{"t":"ghost","id":6}]}'));
console.log('odd', odd.t, (odd as unknown as { id: number }).id, oddLogs[0].refs[0].t, JSON.stringify(oddLogs[0].refs));
