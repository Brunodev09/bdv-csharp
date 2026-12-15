// tsnet phase 2 (web games): dynamic import() evaluates the module (and its dependencies) on demand, once
console.log('before import');
async function main() {
  const m = await import('./phase2_dynamic_import/lazy');
  console.log(m.value(), m.counter);
  m.bump();
  const again = await import('./phase2_dynamic_import/lazy');
  console.log(again.counter, again.value());
}
main().then(() => console.log('done'));
console.log('after main()');
