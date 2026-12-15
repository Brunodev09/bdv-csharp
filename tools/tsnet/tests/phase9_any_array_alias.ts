// tsnet phase 9 (MALLEUS): an `any[]` member returned as a typed array is the same JS array — pushes, splices and sorts
// through the typed result reach the stored one (villagers' `mobs = () => (ext().mobs ??= [])` typed MobRec[]); values
// stored through a mistyped container come back as themselves.
interface Mob { id: string; phase: string }
interface Ext { v: number; mobs?: any[]; }
const store: { ext?: Ext } = {};
function ext(): Ext { if (!store.ext) store.ext = { v: 1 }; return store.ext; }
const mobs = (): Mob[] => (ext().mobs ??= []);
mobs().push({ id: 'a', phase: 'gather' });
mobs().push({ id: 'b', phase: 'done' });
console.log(mobs().length, mobs().map(m => m.id).join(','));
const live = mobs();
live.splice(0, 1);
console.log(mobs().length, mobs()[0].id);
live.unshift({ id: 'z', phase: 'x' });
live.sort((p, q) => p.id < q.id ? -1 : 1);
console.log(mobs().map(m => m.id).join(','), JSON.stringify(store.ext));
// a typed value stored through `any` into a container typed otherwise, read back as its own type
const geos = new Map<string, number[]>();
const parts = [{ geo: 1, mat: 'wood' }, { geo: 2, mat: 'iron' }];
geos.set('cart', parts as any);
const back = geos.get('cart') as any as { geo: number; mat: string }[];
console.log(back.length, back[1].mat);
