// tsnet phase 2 (Darker Below): calls through a dynamic import's namespace — in a .then callback captured by a closure,
// on an awaited import with an optional call, and a function value called through a type assertion
type Fn = (n: number) => number;
let later: Fn | null = null;
function load(): Promise<void> {
  return import('./phase2_import_calls/lazy').then(m => { later = (n) => m.value() + n; m.bump(); });
}
function twice(a: number, b?: number): number { return a * 2 + (b ?? 0); }
async function main() {
  console.log('start');
  await load();
  console.log(later ? later(1) : -1);
  (await import('./phase2_import_calls/lazy')).bump?.();
  const ns = await import('./phase2_import_calls/lazy');
  console.log(ns.counter, ns.value());
  const r = (twice as (a: number, b?: number) => number)(3, 4);
  const r2 = (twice)(5);
  console.log(r, r2);
}
main().then(() => console.log('done'));
