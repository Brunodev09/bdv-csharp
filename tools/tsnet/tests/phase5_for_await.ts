// for await over arrays of promises and async generators, early break from async generator (finally runs)
const sleep = (ms: number) => new Promise<void>(r => setTimeout(r, ms));
async function* ticker(n: number) {
  try { for (let i = 0; i < n; i++) { await sleep(5); yield i * i; } } finally { console.log('ticker finally'); }
}
async function* fromList<T>(xs: T[]) { for (const x of xs) yield x; }
async function main() {
  const out: number[] = [];
  for await (const v of ticker(4)) out.push(v);
  console.log(out.join());
  for await (const v of ticker(10)) { if (v > 3) { console.log('break at', v); break; } }
  const promised = [Promise.resolve('a'), new Promise<string>(r => setTimeout(() => r('b'), 30)), 'c'];
  const got: string[] = [];
  for await (const s of promised) got.push(s);
  console.log(got.join());
  let sum = 0;
  for await (const x of fromList([1, 2, 3])) sum += x;
  console.log(sum);
  const g = ticker(2);
  console.log(JSON.stringify(await g.next()), JSON.stringify(await g.next()), JSON.stringify(await g.next()), JSON.stringify(await g.next()));
}
main();
// async generator methods (classes, object literals), function expressions, next(v) / return / throw on them
class Feed { constructor(private items: string[]) {} async *[Symbol.asyncIterator]() { for (const x of this.items) { await sleep(1); yield x; } } async *pairs() { for (let i = 0; i + 1 < this.items.length; i += 2) yield this.items[i] + this.items[i + 1]; } }
const feedObj = { async *countdown(n: number) { while (n > 0) { yield n--; await sleep(1); } } };
const twice = async function* (src: AsyncIterable<number>) { for await (const v of src) yield v * 2; };
async function echo(): Promise<string> {
  async function* talk(): AsyncGenerator<string, string, string> { let got = yield 'hello?'; while (got !== 'bye') got = yield `you said ${got}`; return 'over'; }
  const t = talk();
  const out = [(await t.next()).value, (await t.next('hi')).value, (await t.next('bye')).value, JSON.stringify(await t.next())];
  const t2 = talk();
  await t2.next();
  out.push(JSON.stringify(await t2.return('stopped')));
  return out.join(' | ');
}
(async () => {
  const seen: string[] = [];
  for await (const p of new Feed(['a', 'b', 'c', 'd']).pairs()) seen.push(p);
  for await (const n of twice(feedObj.countdown(3))) seen.push(String(n));
  console.log(seen.join(','), await echo());
})();
(async () => { const got: string[] = []; for await (const x of new Feed(['p', 'q'])) got.push(x); console.log('feed', got.join('')); })();
async function* inner2(): AsyncGenerator<number, string, unknown> { yield 1; await sleep(2); yield 2; return 'inner-done'; }
async function* outer2(): AsyncGenerator<number | string, void, unknown> { const r = yield* inner2(); yield r; yield* [10, Promise.resolve(20)]; }
(async () => { const got: unknown[] = []; for await (const x of outer2()) got.push(x); console.log('delegated', got.join(',')); })();
