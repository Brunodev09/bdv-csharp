// interfaces, optional props, nested objects, readonly, index signatures
interface Stats { str: number; dex: number; int?: number; }
interface Unit { readonly id: number; name: string; stats: Stats; tags?: string[]; owner?: { name: string; team?: number } }
const units: Unit[] = [
  { id: 1, name: 'knight', stats: { str: 9, dex: 3 }, tags: ['melee'] },
  { id: 2, name: 'mage', stats: { str: 2, dex: 4, int: 10 }, owner: { name: 'p1' } },
  { id: 3, name: 'rogue', stats: { str: 4, dex: 9, int: 0 }, owner: { name: 'p2', team: 0 } },
];
for (const u of units) {
  console.log(u.id, u.name, u.stats.int ?? 'n/a', u.stats.int || 'falsy', u.tags?.length ?? 0, u.owner?.name ?? '-', u.owner?.team ?? -1, 'int' in u.stats, u.tags?.[0]);
}
console.log(JSON.stringify(units[1]), JSON.stringify(units.map(u => u.stats)));
const power = (u: Unit) => u.stats.str * 2 + u.stats.dex + (u.stats.int ?? 0) * 3;
console.log(units.map(power).join(), units.slice().sort((a, b) => power(b) - power(a)).map(u => u.name).join('>'));
interface Dict { [key: string]: number | undefined; }
const d: Dict = { a: 1 };
d.b = undefined;
console.log(Object.keys(d).join(), JSON.stringify(d), d.c, 'b' in d, d.b === undefined);
units[0].stats.int = 1;
units[0].tags?.push('heavy');
console.log(JSON.stringify(units[0]));
const opt: { a?: number; b?: string | null } = {};
console.log(opt.a, opt.b, JSON.stringify(opt), Object.keys(opt).length);
opt.b = 'set';
console.log(JSON.stringify(opt), opt.b ?? 'nullish');   // (b = null on an optional member reads as missing: documented deviation)
