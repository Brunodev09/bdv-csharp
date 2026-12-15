// generic classes: containers, Map<K,V> wrappers, pools, event bus
class DefaultMap<K, V> {
  private m = new Map<K, V>();
  constructor(private make: () => V) {}
  get(k: K): V { let v = this.m.get(k); if (v === undefined) { v = this.make(); this.m.set(k, v); } return v; }
  entries() { return [...this.m.entries()]; }
  get size() { return this.m.size; }
}
const groups = new DefaultMap<string, number[]>(() => []);
for (const w of ['apple', 'avocado', 'banana', 'cherry', 'blueberry']) groups.get(w[0]).push(w.length);
console.log(groups.size, JSON.stringify(groups.entries()));
class Pool<T> {
  private free: T[] = [];
  created = 0;
  constructor(private factory: () => T, private reset: (t: T) => void) {}
  acquire(): T { const t = this.free.pop(); if (t !== undefined) return t; this.created++; return this.factory(); }
  release(t: T) { this.reset(t); this.free.push(t); }
}
const pool = new Pool(() => ({ x: 0, y: 0, alive: false }), p => { p.x = p.y = 0; p.alive = false; });
const a = pool.acquire(), b = pool.acquire();
a.x = 5; a.alive = true;
pool.release(a);
const c = pool.acquire();
console.log(pool.created, c === a, JSON.stringify(c), b === c);
type Listener<T> = (payload: T) => void;
class Bus<Events extends Record<string, unknown>> {
  private ls: { [K in keyof Events]?: Listener<Events[K]>[] } = {};
  on<K extends keyof Events>(k: K, f: Listener<Events[K]>) { (this.ls[k] ??= []).push(f); }
  emit<K extends keyof Events>(k: K, p: Events[K]) { for (const f of this.ls[k] ?? []) f(p); }
}
const bus = new Bus<{ hit: { dmg: number }; die: string }>();
const out: string[] = [];
bus.on('hit', p => out.push('hit' + p.dmg));
bus.on('die', s => out.push('die:' + s));
bus.on('hit', p => out.push('again' + p.dmg * 2));
bus.emit('hit', { dmg: 3 }); bus.emit('die', 'orc'); bus.emit('hit', { dmg: 1 });
console.log(out.join(' '));
class Ring<T> {
  private buf: (T | undefined)[]; private head = 0; private n = 0;
  constructor(private cap: number) { this.buf = new Array<T | undefined>(cap).fill(undefined); }
  push(x: T) { this.buf[(this.head + this.n) % this.cap] = x; if (this.n < this.cap) this.n++; else this.head = (this.head + 1) % this.cap; }
  toArray(): T[] { return Array.from({ length: this.n }, (_, i) => this.buf[(this.head + i) % this.cap] as T); }
}
const ring = new Ring<number>(3);
for (let i = 1; i <= 7; i++) { ring.push(i); if (i % 2) console.log(i, ring.toArray().join()); }
