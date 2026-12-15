// tsnet phase 8 (Dive or Die's Continue): a dynamic object (JSON.parse, an `any` literal) returned as a GENERIC object type
// — `loadGame<T>(): { meta: SaveMeta; data: T } | null` — is materialised as that type's instantiation (a copy, or a live
// view when it has accessors), as JS returns the object itself. It used to throw inside the function's try, so the save
// silently failed to load.
interface SaveMeta { slot: number; day: number; savedAt: number; label: string }
interface Survivor { id: string; alive: boolean; hp: number; traits: string[] }
interface GameState { day: number; seed: number; survivors: Survivor[]; flags: Record<string, boolean>; data: Record<string, any>; moon: string | null }
const store = new Map<string, string>();
function saveGame(slot: number, data: unknown, meta: Omit<SaveMeta, 'slot' | 'savedAt'>) {
  store.set(`save.${slot}`, JSON.stringify({ meta: { ...meta, slot, savedAt: 1792477545772 }, data }));
  return true;
}
function loadGame<T = any>(slot: number): { meta: SaveMeta; data: T } | null {
  try { const s = store.get(`save.${slot}`); return s ? JSON.parse(s) : null; } catch (e) { console.log('load failed', String(e)); return null; }
}
const game: { state: GameState | null; slot: number } = { state: null, slot: 0 };
function load(slot: number): GameState | null {
  const r = loadGame<GameState>(slot); if (!r) return null;
  game.state = r.data; game.slot = slot;
  const s = game.state;
  s.data ??= {}; s.flags ??= {};
  console.log('meta', r.meta.day, r.meta.label, r.meta.slot, r.meta.savedAt);
  return s;
}
const st: GameState = { day: 4, seed: 7, survivors: [{ id: 'ned', alive: false, hp: 0, traits: ['stoic'] }, { id: 'ada', alive: true, hp: 80, traits: [] }], flags: { divedToday: true }, data: { lighthouse: { genDay: 3, cands: ['x'] } }, moon: null };
saveGame(0, st, { day: st.day, label: `Day ${st.day}` });
const s = load(0);
console.log('loaded', !!s, s?.day, s?.survivors.length, s?.survivors[1].id, s?.survivors[1].hp, s?.flags.divedToday, s?.data.lighthouse.cands[0], s!.moon, s!.moon === null);
s!.survivors[1].hp -= 5; s!.survivors.push({ id: 'bo', alive: true, hp: 10, traits: [] });
console.log('after', JSON.stringify(game.state));
console.log('meta list', [0, 1].map(i => loadGame(i)?.meta.label ?? 'empty').join(','));

// two type parameters, nested in an array
interface Pair<A, B> { a: A; b: B; tag: string }
function pairs<A, B>(json: string): Pair<A, B>[] { return JSON.parse(json); }
const ps = pairs<number, string[]>('[{"a":1,"b":["x","y"],"tag":"p1"},{"a":2,"b":[],"tag":"p2"}]');
console.log('pairs', ps.length, ps[0].a + ps[1].a, ps[0].b.join('+'), ps[1].tag);
function first<A, B>(json: string): Pair<A, B> { return JSON.parse(json); }
const p1 = first<string, number>('{"a":"s","b":3,"tag":"one","extra":true}');
console.log('first', p1.a, p1.b * 2, p1.tag, JSON.stringify(p1));

// an object with a getter seen as a generic shape: read live (a view, not a copy)
interface Box<T> { value: T; label: string }
function asBox<T>(o: any): Box<T> { return o; }
let n = 1;
const live: any = { get value() { return n * 10; }, label: 'live' };
const bx = asBox<number>(live);
n = 4;
console.log('live', bx.value, bx.label);
