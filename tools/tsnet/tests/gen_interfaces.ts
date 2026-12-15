// generic interfaces, generic type aliases, Result/Option patterns
interface Result<T, E = string> { ok: boolean; value?: T; error?: E }
const ok = <T,>(value: T): Result<T> => ({ ok: true, value });
const err = <T,>(error: string): Result<T> => ({ ok: false, error });
function parseIntSafe(s: string): Result<number> { const n = Number(s); return Number.isInteger(n) ? ok(n) : err(`bad int: ${s}`); }
for (const s of ['12', 'x', '3.5', '-7', '']) { const r = parseIntSafe(s); console.log(JSON.stringify(s), r.ok, r.value ?? r.error); }
type Option<T> = { some: true; value: T } | { some: false };
const some = <T,>(value: T): Option<T> => ({ some: true, value });
const none: Option<never> = { some: false };
function mapOpt<T, U>(o: Option<T>, f: (t: T) => U): Option<U> { return o.some ? some(f(o.value)) : none; }
const show = <T,>(o: Option<T>) => (o.some ? `Some(${o.value})` : 'None');
console.log(show(mapOpt(some(4), x => x * x)), show(mapOpt(none as Option<number>, x => x + 1)), show(mapOpt(some('a'), s => s + '!')));
interface Repo<T extends { id: string }> { add(t: T): void; get(id: string): T | undefined; all(): T[] }
class MemRepo<T extends { id: string }> implements Repo<T> {
  private store: Record<string, T> = {};
  add(t: T) { this.store[t.id] = t; }
  get(id: string) { return this.store[id]; }
  all() { return Object.values(this.store); }
}
const repo: Repo<{ id: string; qty: number }> = new MemRepo<{ id: string; qty: number }>();
repo.add({ id: 'b', qty: 2 }); repo.add({ id: 'a', qty: 5 }); repo.add({ id: 'b', qty: 9 });
console.log(repo.get('b')?.qty, repo.get('z'), repo.all().map(x => x.id + x.qty).join());
interface Pair<K, V> { key: K; val: V }
type Dict<V> = Record<string, V>;
const pairs: Pair<string, number>[] = [{ key: 'x', val: 1 }, { key: 'y', val: 2 }];
const dict: Dict<number> = Object.fromEntries(pairs.map(p => [p.key, p.val]));
console.log(JSON.stringify(dict));
type Tree<T> = { value: T; children: Tree<T>[] };
const t: Tree<string> = { value: 'root', children: [{ value: 'a', children: [] }, { value: 'b', children: [{ value: 'c', children: [] }] }] };
const walk = <T,>(n: Tree<T>, d = 0): string[] => [`${'-'.repeat(d)}${n.value}`, ...n.children.flatMap(c => walk(c, d + 1))];
console.log(walk(t).join(' '));
