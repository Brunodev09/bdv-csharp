// tsnet phase 5 (Fold of the Lamb's telegraphs): a user interface extending a built-in — `interface Telegraph extends
// Promise<void> { cancel(): void }` filled by `const p = new Promise(…) as Telegraph; p.cancel = …` — is the built-in
// itself: awaitable, then-able, in Promise.all, its own members live beside it; a type parameter constrained to it.
interface Telegraph extends Promise<void> { cancel(): void; label?: string }
function run(label: string): Telegraph {
  let done = () => {};
  const p = new Promise<void>(res => { done = () => res(); }) as Telegraph;
  p.cancel = () => { console.log('cancel', label); done(); };
  p.label = label;
  return p;
}
class Boss {
  teles = new Set<Telegraph>();
  tg<T extends Telegraph>(t: T): T { this.teles.add(t); t.then(() => { this.teles.delete(t); console.log('settled', t.label, this.teles.size); }); return t; }
  abort() { for (const t of this.teles) t.cancel(); }
}
const b = new Boss();
const a = b.tg(run('a')), c = b.tg(run('c'));
console.log(b.teles.size, a.label, typeof a.cancel, a instanceof Promise);
Promise.all([a, c]).then(() => console.log('all done'));
b.abort();

interface Path extends Array<number> { closed: boolean }
const path = [1, 2, 3] as Path;
path.closed = true;
path.push(4);
console.log(path.length, path.closed, path.map(x => x * 2).join(','), Array.isArray(path));
(async () => { const t = run('z'); setTimeout(() => t.cancel(), 1); await t; console.log('awaited', t.label); })();
