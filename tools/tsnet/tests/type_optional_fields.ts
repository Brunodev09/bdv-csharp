// optional fields & params in practice: defaults via ??, undefined vs missing in spread/JSON/keys, Partial updates
interface Opts { speed?: number; name?: string; tags?: string[]; nested?: { a?: number } }
const withDefaults = (o: Opts) => ({ speed: o.speed ?? 1, name: o.name ?? 'anon', tags: o.tags ?? [], a: o.nested?.a ?? -1 });
for (const o of [{}, { speed: 0 }, { name: '' }, { nested: {} }, { nested: { a: 0 } }, { tags: ['x'] }] as Opts[]) console.log(JSON.stringify(o), JSON.stringify(withDefaults(o)), Object.keys(o).length);
const base: Required<Opts> = { speed: 5, name: 'base', tags: ['t'], nested: { a: 1 } };
const patch: Partial<Opts> = { name: 'patched' };   // (explicitly-undefined members read as missing in tsnet: documented deviation)
const merged = { ...base, ...patch };
console.log(JSON.stringify(merged), merged.speed, 'speed' in merged);
const clean = Object.fromEntries(Object.entries(patch).filter(([, v]) => v !== undefined));
console.log(JSON.stringify({ ...base, ...clean }));
function area(w: number, h?: number) { return w * (h ?? w); }
console.log(area(3), area(3, 4), area(3, 0), area(3, undefined));
class Cfg { constructor(public a?: number, public b: string = 'B', public c?: boolean) {} }
console.log(JSON.stringify(new Cfg()), JSON.stringify(new Cfg(1, undefined, false)), Object.keys(new Cfg()).join());
