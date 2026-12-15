// thenables: objects with a then method are adopted by await, Promise.resolve, async returns and then-callbacks
const log: string[] = [];
const later = { then(resolve: (v: number) => void) { log.push('then called'); resolve(42); } };
class Deferred<T> {
  constructor(private v: T) {}
  then(res: (v: T) => void, rej?: (e: unknown) => void) { setTimeout(() => res(this.v), 1); }
}
const failing = { then(_: (v: number) => void, reject: (e: unknown) => void) { reject(new Error('nope')); } };
async function main() {
  const a = await later;
  console.log('awaited', a, log.join());
  const b = await new Deferred('deferred');
  console.log('awaited class thenable', b);
  const c = await Promise.resolve(later);
  console.log('Promise.resolve', c);
  try { await failing; } catch (e) { console.log('rejected', (e as Error).message); }
  const d = await Promise.resolve(1).then(() => new Deferred(9) as unknown as PromiseLike<number>);
  console.log('then returning a thenable', d);
  const nested = { then(r: (v: unknown) => void) { r(new Deferred('inner')); } };
  console.log('nested', await nested);
  const once = { then(r: (v: number) => void) { r(1); r(2); } };
  console.log('first call wins', await once);
}
async function returnsThenable(): Promise<number> { return later as unknown as Promise<number>; }
main().then(() => returnsThenable()).then(v => console.log('async return of a thenable', v));
console.log('sync end');
