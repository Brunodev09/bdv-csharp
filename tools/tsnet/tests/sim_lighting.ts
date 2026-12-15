// grid light propagation: multiple colored-ish light sources, integer falloff BFS, walls block, max-combine
const map = [
  '####################',
  '#..........#.......#',
  '#..A.......#...B...#',
  '#..........#.......#',
  '#####.######.......#',
  '#..................#',
  '#.......C..........#',
  '####################',
];
const H = map.length, W = map[0].length;
const sources: Record<string, number> = { A: 6, B: 9, C: 4 };
const light: number[][] = map.map(r => [...r].map(() => 0));
const owner: string[][] = map.map(r => [...r].map(() => ' '));
for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
  const s = map[y][x];
  if (!(s in sources)) continue;
  const q: [number, number, number][] = [[x, y, sources[s]]];
  const seen = new Set<number>([y * W + x]);
  while (q.length) {
    const [cx, cy, lv] = q.shift()!;
    if (lv > light[cy][cx]) { light[cy][cx] = lv; owner[cy][cx] = s; }
    if (lv <= 1) continue;
    for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
      const nx = cx + dx, ny = cy + dy, k = ny * W + nx;
      if (map[ny][nx] === '#' || seen.has(k)) continue;
      seen.add(k); q.push([nx, ny, lv - 1]);
    }
  }
}
console.log(map.map((r, y) => [...r].map((c, x) => (c === '#' ? '#' : light[y][x] ? String(light[y][x]) : '.')).join('')).join('\n'));
console.log(owner.map(r => r.join('')).join('\n'));
const total = light.flat().reduce((a, b) => a + b, 0), lit = light.flat().filter(v => v > 0).length;
console.log('total', total, 'lit', lit, 'avg', (total / lit).toFixed(4));
