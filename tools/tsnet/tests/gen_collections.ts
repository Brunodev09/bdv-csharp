// generic collection helpers: priority queue, multimap, LRU cache
class MinHeap<T> {
  private a: T[] = [];
  constructor(private less: (x: T, y: T) => boolean) {}
  get size() { return this.a.length; }
  push(x: T) { const a = this.a; a.push(x); let i = a.length - 1; while (i > 0) { const p = (i - 1) >> 1; if (!this.less(a[i], a[p])) break; [a[i], a[p]] = [a[p], a[i]]; i = p; } }
  pop(): T | undefined {
    const a = this.a; if (!a.length) return undefined;
    const top = a[0], last = a.pop()!;
    if (a.length) { a[0] = last; let i = 0; for (;;) { const l = 2 * i + 1, r = l + 1; let m = i; if (l < a.length && this.less(a[l], a[m])) m = l; if (r < a.length && this.less(a[r], a[m])) m = r; if (m === i) break; [a[i], a[m]] = [a[m], a[i]]; i = m; } }
    return top;
  }
}
const h = new MinHeap<{ p: number; name: string }>((x, y) => x.p < y.p || (x.p === y.p && x.name < y.name));
for (const [p, name] of [[5, 'e'], [1, 'a'], [3, 'c'], [1, 'b'], [4, 'd'], [3, 'b']] as [number, string][]) h.push({ p, name });
const order: string[] = [];
while (h.size) { const x = h.pop()!; order.push(x.p + x.name); }
console.log(order.join(' '));
class MultiMap<K, V> {
  private m = new Map<K, V[]>();
  add(k: K, v: V) { const l = this.m.get(k); if (l) l.push(v); else this.m.set(k, [v]); return this; }
  get(k: K): readonly V[] { return this.m.get(k) ?? []; }
  keys() { return [...this.m.keys()]; }
}
const mm = new MultiMap<number, string>().add(2, 'b').add(1, 'a').add(2, 'bb');
console.log(mm.keys().join(), mm.get(2).join(), mm.get(3).length);
class LRU<K, V> {
  private m = new Map<K, V>();
  constructor(private cap: number) {}
  get(k: K): V | undefined { if (!this.m.has(k)) return undefined; const v = this.m.get(k)!; this.m.delete(k); this.m.set(k, v); return v; }
  set(k: K, v: V) { this.m.delete(k); this.m.set(k, v); if (this.m.size > this.cap) this.m.delete(this.m.keys().next().value!); }
  dump() { return [...this.m].map(([k, v]) => `${k}=${v}`).join(','); }
}
const lru = new LRU<string, number>(3);
lru.set('a', 1); lru.set('b', 2); lru.set('c', 3); lru.get('a'); lru.set('d', 4); lru.set('b', 20); lru.set('e', 5);
console.log(lru.dump(), lru.get('c'), lru.get('a'));
