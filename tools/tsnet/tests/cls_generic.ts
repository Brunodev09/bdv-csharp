// generic classes with methods, constraints, interfaces implemented
interface Comparable<T> { compareTo(o: T): number; }
class Version implements Comparable<Version> {
  constructor(public major: number, public minor: number) {}
  compareTo(o: Version) { return this.major - o.major || this.minor - o.minor; }
  toString() { return `v${this.major}.${this.minor}`; }
}
class SortedList<T extends Comparable<T>> {
  private items: T[] = [];
  add(x: T) { let i = 0; while (i < this.items.length && this.items[i].compareTo(x) <= 0) i++; this.items.splice(i, 0, x); return this; }
  get size() { return this.items.length; }
  first(): T | undefined { return this.items[0]; }
  toArray() { return [...this.items]; }
}
const sl = new SortedList<Version>().add(new Version(1, 2)).add(new Version(0, 9)).add(new Version(1, 0)).add(new Version(1, 2));
console.log(sl.size, String(sl.first()), sl.toArray().join(' '));
class Stack<T> {
  private data: T[] = [];
  push(...xs: T[]) { this.data.push(...xs); return this.data.length; }
  pop(): T | undefined { return this.data.pop(); }
  peek(): T | undefined { return this.data[this.data.length - 1]; }
  map<U>(f: (x: T) => U): Stack<U> { const s = new Stack<U>(); s.push(...this.data.map(f)); return s; }
  toString() { return `Stack(${this.data.join(',')})`; }
}
const st = new Stack<number>();
console.log(st.push(1, 2, 3), st.pop(), st.peek(), String(st.map(x => x * 1.5)), `${st.map(String).map(s => s + '!')}`);
class Pair<A, B> { constructor(public first: A, public second: B) {} swap(): Pair<B, A> { return new Pair(this.second, this.first); } }
const pr = new Pair('k', 42).swap();
console.log(pr.first + 1, pr.second.toUpperCase(), JSON.stringify(pr));
class Cache<K, V> {
  private m = new Map<K, V>();
  hits = 0; misses = 0;
  constructor(private compute: (k: K) => V) {}
  get(k: K): V { if (this.m.has(k)) { this.hits++; return this.m.get(k)!; } this.misses++; const v = this.compute(k); this.m.set(k, v); return v; }
}
const fibc: Cache<number, number> = new Cache<number, number>(n => (n < 2 ? n : fibc.get(n - 1) + fibc.get(n - 2)));
console.log(fibc.get(50), fibc.hits, fibc.misses);
