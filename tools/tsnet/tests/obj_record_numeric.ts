// records keyed by numeric ids: insertion order vs numeric order, for..in, deleting, keys are strings
const byId: Record<number, { name: string }> = {};
for (const id of [42, 7, 1000, 3, 7, 15]) byId[id] = { name: 'n' + id };
console.log(Object.keys(byId).join(), Object.keys(byId).map(k => typeof k).join(), Object.values(byId).map(v => v.name).join());
const ks: string[] = [];
for (const k in byId) ks.push(k);
console.log(ks.join(), ks.map(Number).reduce((a, b) => a + b, 0));
delete byId[7];
byId[5] = { name: 'five' };
console.log(Object.keys(byId).join(), byId[5].name, byId[7], 7 in byId, '5' in byId);
const sparseCounts: Record<number, number> = {};
for (const v of [3, 1, 3, 2, 3, 1, 100, -1]) sparseCounts[v] = (sparseCounts[v] ?? 0) + 1;
console.log(JSON.stringify(sparseCounts), Object.entries(sparseCounts).sort((a, b) => b[1] - a[1] || Number(a[0]) - Number(b[0])).map(([k, v]) => k + 'x' + v).join(' '));
const grid: Record<string, number> = {};
for (let y = -1; y <= 1; y++) for (let x = -1; x <= 1; x++) grid[`${x},${y}`] = x * y;
console.log(Object.keys(grid).join(' '), Object.values(grid).join());
