// Promise.all / allSettled / race / any with timers and immediate values
const delay = <T,>(ms: number, v: T, fail = false) => new Promise<T>((res, rej) => setTimeout(() => (fail ? rej(new Error('fail:' + v)) : res(v)), ms));
async function main() {
  const log: string[] = [];
  const all = await Promise.all([delay(30, 'slow'), delay(10, 'fast'), 'plain', Promise.resolve(4)]);
  log.push('all ' + all.join());
  const race = await Promise.race([delay(50, 'r50'), delay(15, 'r15'), delay(30, 'r30')]);
  log.push('race ' + race);
  try { await Promise.all([delay(20, 'ok'), delay(5, 'bad', true), delay(40, 'late')]); } catch (e) { log.push('all-rejected ' + (e as Error).message); }
  const settled = await Promise.allSettled([delay(5, 'x'), delay(10, 'y', true), 3]);
  log.push('settled ' + settled.map(s => (s.status === 'fulfilled' ? 'F:' + s.value : 'R:' + (s.reason as Error).message)).join(' '));
  const any = await Promise.any([delay(10, 'a', true), delay(20, 'b'), delay(30, 'c')]);
  log.push('any ' + any);
  try { await Promise.any([delay(1, 'p', true), Promise.reject(new Error('q'))]); } catch (e) { log.push('any-all-failed ' + (e as Error).name + ' ' + (e as AggregateError).errors.length); }
  const empty = await Promise.all([]);
  log.push('empty ' + empty.length);
  const raceImmediate = await Promise.race([delay(5, 'timer'), 'immediate']);
  log.push('race-immediate ' + raceImmediate);
  const order: string[] = [];
  await Promise.all([3, 1, 2].map(async n => { await delay(n * 10, n); order.push('done' + n); }));
  log.push(order.join(','));
  console.log(log.join('\n'));
}
main();
