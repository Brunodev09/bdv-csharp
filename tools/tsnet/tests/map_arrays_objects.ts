// Map of arrays / objects, grouping, counting, adjacency lists
interface Unit { id: number; team: string; hp: number }
const units: Unit[] = [{ id: 1, team: 'red', hp: 5 }, { id: 2, team: 'blue', hp: 9 }, { id: 3, team: 'red', hp: 0 }, { id: 4, team: 'green', hp: 2 }, { id: 5, team: 'blue', hp: 1 }];
const byTeam = new Map<string, Unit[]>();
for (const u of units) { const l = byTeam.get(u.team); if (l) l.push(u); else byTeam.set(u.team, [u]); }
for (const [team, us] of byTeam) console.log(team, us.map(u => u.id).join(), us.reduce((s, u) => s + u.hp, 0));
const byId = new Map(units.map(u => [u.id, u] as const));
byId.get(3)!.hp = 7;
console.log(units[2].hp, byId.size, [...byId.keys()].filter(k => byId.get(k)!.hp > 4).join());
const graph = new Map<string, string[]>();
const edges = [['a', 'b'], ['a', 'c'], ['b', 'd'], ['c', 'd'], ['d', 'e'], ['e', 'a']];
for (const [x, y] of edges) { if (!graph.has(x)) graph.set(x, []); graph.get(x)!.push(y); }
const reach = (start: string) => { const seen = new Set([start]); const q = [start]; while (q.length) { const c = q.shift()!; for (const n of graph.get(c) ?? []) if (!seen.has(n)) { seen.add(n); q.push(n); } } return [...seen]; };
console.log(reach('a').join(), reach('d').join(), reach('z').join());
const indeg = new Map<string, number>();
for (const [, y] of edges) indeg.set(y, (indeg.get(y) ?? 0) + 1);
console.log([...indeg].sort().map(([k, v]) => k + v).join(' '));
const memo = new Map<string, number>();
const paths = (r: number, c: number): number => { if (r === 0 || c === 0) return 1; const k = r + ',' + c; if (memo.has(k)) return memo.get(k)!; const v = paths(r - 1, c) + paths(r, c - 1); memo.set(k, v); return v; };
console.log(paths(10, 10), paths(16, 16), memo.size);
const setOfArrs = new Set<number[]>();
const p = [1, 2];
setOfArrs.add(p); setOfArrs.add(p); setOfArrs.add([1, 2]);
console.log(setOfArrs.size);
