type Cb = (payload: any) => void;
const map = new Map<string, Set<Cb>>();
const events = {
  on(name: string, cb: Cb): () => void { let s = map.get(name); if (!s) map.set(name, (s = new Set())); s.add(cb); return () => s!.delete(cb); },
  emit(name: string, payload?: any) { const s = map.get(name); if (!s) return; for (const cb of [...s]) { try { cb(payload); } catch (e) { console.log('handler failed', e); } } },
};
const safe = <A extends any[]>(fn: (...a: A) => void) => (...a: A) => { try { fn(...a); } catch (e) { console.log('[audio]', e); } };
function on(name: string, cb: (p: any) => void) { events.on(name, safe(cb)); }
on('x', (p: any) => console.log('got', p?.kind, typeof p));
events.emit('x', { kind: 'dive' });
interface Impl { sfx(id: string, o?: any): void; duck(l: number, d: number): void; unlock(): void }
let impl: Impl | null = null;
impl = {
  sfx: safe((id, o) => { console.log('sfx', id, o?.vol); }),
  duck: safe((l, d) => console.log('duck', l + d)),
  unlock: safe(() => console.log('unlock')),
};
impl.sfx('hit', { vol: 2 }); impl.duck(1, 2); impl.unlock();
const w = safe((a: number, b: string) => console.log('two', a, b));
w(3, 'q');
// a fixed-arity function (with an optional parameter) through a generic rest wrapper that returns a value
const twice = <A extends unknown[]>(fn: (...a: A) => number) => (...a: A): number => fn(...a) * 2;
const add = (x: number, y = 3) => x + y;
const add2 = twice(add);
console.log(add2(1), add2(1, 5));
// a callback list typed by a rest signature, fed plain handlers
const subs: ((...a: any[]) => void)[] = [];
const sub = (h: (kind: string, n: number) => void) => { subs.push(h as (...a: any[]) => void); };
sub((k, n) => console.log('sub', k, n));
for (const h of subs) h('ev', 4);
