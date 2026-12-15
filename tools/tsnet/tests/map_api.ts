// Map/Set API surface: forEach args, spread, size, from entries, entries/values/keys, chaining
const m = new Map([['one', 1], ['two', 2], ['three', 3]]);
console.log(m.size, m.has('two'), m.get('four') ?? 'none', JSON.stringify([...m.values()]), JSON.stringify(Array.from(m.keys())), JSON.stringify(Array.from(m)));
const args: string[] = [];
m.forEach((v, k, self) => args.push(`${k}:${v}:${self === m}`));
console.log(args.join(' '));
const copy = new Map(m);
copy.set('one', 100);
console.log(m.get('one'), copy.get('one'), copy.size);
const inverted = new Map([...m].map(([k, v]) => [v, k]));
console.log(inverted.get(2), [...inverted.keys()].join());
const filtered = new Map([...m].filter(([, v]) => v % 2 === 1));
console.log(JSON.stringify([...filtered]));
const s = new Set('mississippi');
console.log(s.size, [...s].join(''), JSON.stringify([...s.entries()].slice(0, 2)), [...s.keys()].join('') === [...s.values()].join(''));
const a = new Set([1, 2, 3, 4]), b = new Set([3, 4, 5]);
const union = new Set([...a, ...b]), inter = new Set([...a].filter(x => b.has(x))), diff = new Set([...a].filter(x => !b.has(x)));
console.log([...union].join(), [...inter].join(), [...diff].join());
console.log(new Set().add(1).add(2).add(1).size, new Map().set('a', 1).set('b', 2).get('b'));
const ent = m.entries();
const first = ent.next();
console.log(JSON.stringify(first.value), first.done, JSON.stringify([...ent]));
const objMap = new Map<string, { hp: number }>([['a', { hp: 1 }]]);
objMap.get('a')!.hp += 10;
console.log(objMap.get('a')!.hp);
const nested = new Map<string, Map<string, number>>();
for (const [r, c, v] of [['r1', 'c1', 1], ['r1', 'c2', 2], ['r2', 'c1', 3]] as [string, string, number][]) { if (!nested.has(r)) nested.set(r, new Map()); nested.get(r)!.set(c, v); }
console.log([...nested].map(([r, row]) => r + '{' + [...row].map(([c, v]) => c + '=' + v).join(',') + '}').join(' '));
