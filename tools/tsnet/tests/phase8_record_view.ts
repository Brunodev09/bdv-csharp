// tsnet phase 8 (Dive or Die's Fishing Hut): a record / dynamic object seen through an object type (`b.data as FData`, an
// `any` bag asserted to a shape, a record passed where a shape is expected) is that very object, as in JS: writes through
// the shape reach the record (and its save), and the record's own later reads see them. Only a fresh object (JSON.parse's
// result) may be copied into the shape's class.
interface FData { mode: 'fish' | 'treasure'; manned: string[]; nets: (number | null)[] }
interface BState { tier: number; workers: string[]; data: Record<string, any> }
const state: { buildings: Record<string, BState> } = { buildings: {} };
function bstate(id: string): BState { return (state.buildings[id] ??= { tier: 1, workers: [], data: {} }); }
function fdata(): FData {
  const d = bstate('fh').data as FData;
  d.mode ??= 'fish'; d.manned ??= []; d.nets ??= [null, null, null];
  return d;
}
fdata().manned.push('carp');
fdata().mode = 'treasure';
console.log('fresh', JSON.stringify(state), bstate('fh').data.mode, Object.keys(bstate('fh').data).join(','));
// after a save / load round trip the building data is a parsed object
const loaded = JSON.parse(JSON.stringify(state)) as { buildings: Record<string, BState> };
state.buildings = loaded.buildings;
fdata().manned.push('eel');
fdata().nets[1] = 3;
console.log('loaded', JSON.stringify(state), bstate('fh').data.manned.length);
// an untouched building's data gets its defaults on first use, saved with it
state.buildings['other'] = { tier: 0, workers: [], data: {} };
const od = state.buildings['other'].data as FData;
od.mode ??= 'fish';
console.log('other', JSON.stringify(state.buildings['other']));

// an `any` bag asserted to a shape: written through the shape, read through the bag
const bag: any = { hp: 3 };
const h = bag as { hp: number; name?: string };
h.hp += 2; h.name = 'x';
console.log('bag', bag.hp, bag.name, JSON.stringify(bag), h === bag);
// a record passed where a shape is expected
function bump(o: { n: number }) { o.n++; }
const rec: Record<string, any> = { n: 1 };
bump(rec as { n: number });
bump(rec as any);
console.log('rec', rec.n);
// a parsed object asserted (fresh): what JS gives
const p = JSON.parse('{"a":1,"b":[1,2]}') as { a: number; b: number[] };
p.b.push(3); p.a++;
console.log('parsed', JSON.stringify(p));
// nested: a record inside a record, asserted at depth
const world: Record<string, any> = { zones: { north: { cleared: false, loot: [] } } };
const north = world.zones.north as { cleared: boolean; loot: string[] };
north.cleared = true; north.loot.push('idol');
console.log('nested', JSON.stringify(world));
