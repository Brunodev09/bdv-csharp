// JSON.parse then reading fields via a typed cast (`as Foo`), round trips of typed data
interface Vec { x: number; y: number }
interface Unit { id: number; name: string; pos: Vec; tags: string[]; hp?: number; owner: string | null; stats: Record<string, number> }
interface Save { version: number; units: Unit[]; meta: { created: string; seed: number } }
const src = '{"version":3,"units":[{"id":1,"name":"knight","pos":{"x":1.5,"y":-2},"tags":["melee","tank"],"hp":30,"owner":"p1","stats":{"str":9,"dex":2}},{"id":2,"name":"archer","pos":{"x":0,"y":4},"tags":[],"owner":null,"stats":{}}],"meta":{"created":"2026-10-05","seed":12345}}';
const save = JSON.parse(src) as Save;
console.log(save.version, save.units.length, save.meta.seed + 1, save.meta.created.split('-')[0]);
for (const u of save.units) console.log(u.id, u.name.toUpperCase(), u.pos.x + u.pos.y, u.tags.join('/') || '-', u.hp ?? 'nohp', u.owner ?? 'none', Object.keys(u.stats).length, u.stats.str ?? 0);
const total = save.units.reduce((s, u) => s + (u.hp ?? 0), 0);
console.log(total, save.units.map(u => u.pos).map(p => Math.hypot(p.x, p.y).toFixed(3)).join());
save.units[1].hp = 12;
save.units.push({ id: 3, name: 'mage', pos: { x: -1, y: -1 }, tags: ['magic'], owner: 'p2', stats: { int: 10 } });
const again = JSON.stringify(save);
console.log(again.length, again === JSON.stringify(JSON.parse(again)));
const back = JSON.parse(again) as Save;
console.log(back.units.map(u => `${u.id}:${u.hp}`).join(), back.units[2].stats.int * 2);
const nums = JSON.parse('[1,2,3]') as number[];
console.log(nums.map(n => n * 2).join(), nums.reduce((a, b) => a + b));
const mapLike = JSON.parse('{"a":1,"b":2}') as Record<string, number>;
console.log(Object.entries(mapLike).map(([k, v]) => k + v * 3).join(), mapLike.c ?? 'missing');
const tuple = JSON.parse('[["a",1],["b",2]]') as [string, number][];
const m = new Map(tuple);
console.log(m.get('b'), m.size, JSON.stringify([...m]));
