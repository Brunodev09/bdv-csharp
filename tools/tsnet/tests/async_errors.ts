// catch of rejected awaits, finally ordering, rethrow in async, rejection through chains, then(onFulfilled, onRejected)
const log: string[] = [];
async function fails(msg: string): Promise<number> { await null; throw new Error(msg); }
async function main() {
  try { await fails('first'); } catch (e) { log.push('caught ' + (e as Error).message); } finally { log.push('finally1'); }
  const v = await fails('second').catch(e => { log.push('catch-handler ' + (e as Error).message); return -1; });
  log.push('recovered ' + v);
  await Promise.reject('plain-string').then(() => log.push('never'), r => log.push('onRejected ' + r));
  await fails('third').then(() => 0).finally(() => log.push('finally-before-catch')).catch(e => log.push('late catch ' + (e as Error).message));
  const r = await Promise.resolve(1).finally(() => { log.push('finally-value-ignored'); return 999; });
  log.push('finally passthrough ' + r);
  try { await Promise.resolve().then(() => { throw new TypeError('in then'); }); } catch (e) { log.push((e as Error).name + ': ' + (e as Error).message); }
  async function rethrow() { try { await fails('inner'); } catch (e) { throw new Error('wrapped(' + (e as Error).message + ')'); } }
  try { await rethrow(); } catch (e) { log.push((e as Error).message); }
  const results = await Promise.all([1, 2, 3].map(n => (n === 2 ? fails('n2').catch(() => 'x') : Promise.resolve(n))));
  log.push('mixed ' + results.join());
}
main().then(() => console.log(log.join('\n')));
