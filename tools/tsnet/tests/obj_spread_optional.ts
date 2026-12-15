// object spread copies only the properties a value actually has (optional members absent → earlier values stay)
interface Def { id: string; name: string; gen?: number; tags?: string[]; flag?: boolean }
const mk = (id: string, name: string, gen = 0, o: Partial<Def> = {}): Def => ({ id, name, gen, ...o });
console.log(JSON.stringify(mk('a', 'A')), JSON.stringify(mk('b', 'B', 2, { gen: 5, flag: false })), JSON.stringify(mk('c', 'C', 1, { name: 'renamed' })));
const base: Def = { id: 'x', name: 'X', tags: ['t'] };
const over: Partial<Def> = { name: 'Y' };
const merged: Def = { ...base, ...over, gen: 3 };
console.log(merged.id, merged.name, merged.tags?.join(), merged.gen, merged.flag);
let n = 0;
const next = () => ++n;
const order: Def = { id: String(next()), ...{ name: String(next()) }, gen: next() };
console.log(order.id, order.name, order.gen);
const p2 = { ...{ a: 1, b: 2 }, b: 3, c: 4 };
console.log(p2, Object.keys(p2).join());
