// tsnet phase 3: console methods as values — saved, replaced (a hook collecting errors that still forwards them), restored
const errors: string[] = [];
async function hook(name: string, f: () => Promise<unknown>) {
  const orig = console.error;
  console.error = (...a: unknown[]) => { errors.push(`${name}: ${a.map(x => (x instanceof Error ? x.message : String(x))).join(' ')}`); orig(...a); };
  try { await f(); } catch (e: any) { errors.push(`${name} threw: ${e?.message ?? e}`); }
  finally { console.error = orig; }
}
const log = console.log;
log('direct', 1, [2, 3]);
async function main() {
  await hook('a', async () => { console.error('boom', 42); throw new Error('bad'); });
  console.error('after restore');
  console.log(errors.join(' | '));
  const warn = console.warn;
  console.warn = (...a: unknown[]) => log('W>', ...a);
  console.warn('x', { y: 1 });
  console.warn = warn;
  console.warn('plain');
}
main();
