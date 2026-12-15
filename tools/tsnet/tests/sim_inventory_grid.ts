// grid inventory packing (Diablo-style): first-fit placement with rotation, removal, compaction pass
type Item = { id: string; w: number; h: number };
const GW = 8, GH = 5;
const grid: string[][] = Array.from({ length: GH }, () => new Array<string>(GW).fill('.'));
const placed = new Map<string, { x: number; y: number; w: number; h: number }>();
const fits = (x: number, y: number, w: number, h: number) => { if (x + w > GW || y + h > GH) return false; for (let j = y; j < y + h; j++) for (let i = x; i < x + w; i++) if (grid[j][i] !== '.') return false; return true; };
const fill = (id: string, x: number, y: number, w: number, h: number, ch: string) => { for (let j = y; j < y + h; j++) for (let i = x; i < x + w; i++) grid[j][i] = ch; };
function place(it: Item): boolean {
  for (const [w, h] of it.w === it.h ? [[it.w, it.h]] : [[it.w, it.h], [it.h, it.w]]) for (let y = 0; y < GH; y++) for (let x = 0; x < GW; x++) if (fits(x, y, w, h)) { fill(it.id, x, y, w, h, it.id); placed.set(it.id, { x, y, w, h }); return true; }
  return false;
}
const remove = (id: string) => { const p = placed.get(id); if (!p) return false; fill(id, p.x, p.y, p.w, p.h, '.'); placed.delete(id); return true; };
const items: Item[] = [{ id: 'A', w: 2, h: 3 }, { id: 'B', w: 1, h: 1 }, { id: 'C', w: 4, h: 2 }, { id: 'D', w: 2, h: 2 }, { id: 'E', w: 1, h: 4 }, { id: 'F', w: 3, h: 1 }, { id: 'G', w: 2, h: 2 }, { id: 'H', w: 5, h: 1 }];
console.log(items.map(it => it.id + (place(it) ? '+' : '-')).join(' '));
console.log(grid.map(r => r.join('')).join('\n'));
console.log(remove('C'), remove('Z'), remove('B'));
const sortedIds = [...placed.keys()].sort((a, b) => placed.get(b)!.w * placed.get(b)!.h - placed.get(a)!.w * placed.get(a)!.h || (a < b ? -1 : 1));
const sizes = sortedIds.map(id => ({ id, ...placed.get(id)! }));
for (const s of sizes) remove(s.id);
console.log(sizes.map(s => s.id + (place({ id: s.id, w: s.w, h: s.h }) ? '+' : '-')).join(' '), place({ id: 'H', w: 5, h: 1 }), place({ id: 'C', w: 4, h: 2 }));
console.log(grid.map(r => r.join('')).join('\n'));
console.log('free', grid.flat().filter(c => c === '.').length);
