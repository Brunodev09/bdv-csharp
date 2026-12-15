// async retry with exponential backoff (timers), deterministic failure schedule, error aggregation and finally
const attemptsLog: string[] = [];
let calls = 0;
async function flakyFetch(name: string): Promise<string> {
  calls++;
  await new Promise<void>(r => setTimeout(r, 1));
  if (name === 'never' || (name === 'flaky' && calls % 3 !== 0)) throw new Error(`${name} failed #${calls}`);
  return `${name}:ok`;
}
async function withRetry<T>(f: () => Promise<T>, tries: number, base: number): Promise<T> {
  const errors: string[] = [];
  for (let i = 0; i < tries; i++) {
    try { const r = await f(); attemptsLog.push(`ok@${i}`); return r; }
    catch (e) { errors.push((e as Error).message); attemptsLog.push(`wait${base * 2 ** i}`); await new Promise<void>(r => setTimeout(r, base * 2 ** i)); }
    finally { attemptsLog.push('f' + i); }
  }
  throw new Error('gave up: ' + errors.join('; '));
}
async function main() {
  console.log(await withRetry(() => flakyFetch('stable'), 3, 2));
  console.log(await withRetry(() => flakyFetch('flaky'), 5, 2));
  try { await withRetry(() => flakyFetch('never'), 3, 1); } catch (e) { console.log((e as Error).message); }
  console.log(attemptsLog.join(' '), 'calls', calls);
}
main();
