// async/await sequencing, await of non-promises, async returning promises, interleaving of two async fns
const log: string[] = [];
async function a() { log.push('a1'); await null; log.push('a2'); await 5; log.push('a3'); return 'A'; }
async function b() { log.push('b1'); await Promise.resolve(); log.push('b2'); const x = await Promise.resolve(7); log.push('b3:' + x); return 'B'; }
async function c(): Promise<string> { log.push('c1'); return Promise.resolve('C'); }
async function main() {
  const pa = a(), pb = b(), pc = c();
  log.push('main-sync');
  const results = [await pa, await pb, await pc];
  log.push('results ' + results.join());
  const nested = await (async () => { log.push('iife'); return await (async () => 'deep')(); })();
  log.push('nested ' + nested);
  const v = await 42;
  log.push(`plain ${v}`);
  for (let i = 0; i < 3; i++) { await undefined; log.push('loop' + i); }
}
main().then(() => console.log(log.join('\n')));
log.push('top-level-after-main');
