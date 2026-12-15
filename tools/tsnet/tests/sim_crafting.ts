// crafting/inventory system: recipes in Maps, recursive requirement resolution, stack limits
type Inv = Map<string, number>;
const recipes = new Map<string, { out: number; needs: [string, number][] }>([
  ['plank', { out: 4, needs: [['log', 1]] }],
  ['stick', { out: 4, needs: [['plank', 2]] }],
  ['torch', { out: 4, needs: [['stick', 1], ['coal', 1]] }],
  ['pickaxe', { out: 1, needs: [['plank', 3], ['stick', 2]] }],
  ['chest', { out: 1, needs: [['plank', 8]] }],
]);
const inv: Inv = new Map([['log', 5], ['coal', 3]]);
const MAX_STACK = 64;
const has = (i: Inv, k: string, n: number) => (i.get(k) ?? 0) >= n;
const add = (i: Inv, k: string, n: number) => { const v = (i.get(k) ?? 0) + n; if (v === 0) i.delete(k); else i.set(k, Math.min(MAX_STACK, v)); };
function craft(item: string, log: string[], depth = 0): boolean {
  const r = recipes.get(item);
  if (!r) return false;
  for (const [need, n] of r.needs) {
    while (!has(inv, need, n)) { if (!craft(need, log, depth + 1)) { log.push(`${'  '.repeat(depth)}missing ${need}`); return false; } }
  }
  for (const [need, n] of r.needs) add(inv, need, -n);
  add(inv, item, r.out);
  log.push(`${'  '.repeat(depth)}crafted ${r.out} ${item}`);
  return true;
}
const show = () => [...inv].sort(([a], [b]) => (a < b ? -1 : 1)).map(([k, v]) => `${k}=${v}`).join(' ');
for (const want of ['pickaxe', 'torch', 'chest', 'torch', 'torch', 'chest', 'pickaxe']) {
  const log: string[] = [];
  const ok = craft(want, log);
  console.log(`${want}: ${ok ? 'OK' : 'FAIL'} | ${show()}`);
  console.log(log.join('\n'));
}
