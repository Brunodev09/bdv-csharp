// indexOf/includes with NaN, -0, objects; find variants on objects
interface E { id: number; name: string; hp: number; }
const es: E[] = [{ id: 1, name: 'orc', hp: 10 }, { id: 2, name: 'elf', hp: 0 }, { id: 3, name: 'orc', hp: 5 }, { id: 4, name: 'imp', hp: 0 }];
console.log(es.find(e => e.name === 'orc')?.id, es.findLast(e => e.name === 'orc')?.id, es.find(e => e.hp > 100)?.id ?? 'none', es.findIndex(e => e.hp === 0), es.findLastIndex(e => e.hp === 0));
const target = es[2];
console.log(es.indexOf(target), es.includes(target), es.indexOf({ ...target }), es.includes({ id: 3, name: 'orc', hp: 5 }));
const vals = [1, NaN, -0, 0, '1', null, undefined] as unknown[];
for (const v of [1, NaN, 0, -0, '1', null, undefined, '0']) console.log(String(v), vals.indexOf(v), vals.lastIndexOf(v), vals.includes(v), vals.findIndex(x => Object.is(x, v)));
const alive = es.filter(e => e.hp > 0).map(e => e.id);
const dead = es.filter(e => !alive.includes(e.id)).map(e => e.name);
console.log(alive.join(), dead.join());
const ids = [5, 3, 9, 3, 5, 1];
console.log(ids.filter((x, i) => ids.indexOf(x) === i).join(), ids.filter((x, i) => ids.lastIndexOf(x) !== i).join(), [...new Set(ids)].join());
console.log([[1], [2]].findIndex(a => a[0] === 2), [[1, 2]].some(([a, b]) => a + b === 3), ['a', 'b'].find((_, i) => i === 1));
