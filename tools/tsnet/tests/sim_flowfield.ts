// flow field pathfinding: Dijkstra integration field from a goal, direction field, many agents following it
const map = ['..........', '.####.###.', '.#......#.', '.#.####.#.', '...#..#...', '.#.#..#.#.', '.#......#.', '.######.#.', '..........'];
const H = map.length, W = map[0].length;
const goal = [5, 4];
const cost = map.map(r => [...r].map(() => Infinity));
cost[goal[1]][goal[0]] = 0;
const open: [number, number][] = [[goal[0], goal[1]]];
while (open.length) {
  open.sort((a, b) => cost[b[1]][b[0]] - cost[a[1]][a[0]] || b[1] - a[1] || b[0] - a[0]);
  const [x, y] = open.pop()!;
  for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1], [1, 1], [1, -1], [-1, 1], [-1, -1]]) {
    const nx = x + dx, ny = y + dy;
    if (nx < 0 || ny < 0 || nx >= W || ny >= H || map[ny][nx] === '#') continue;
    if (dx && dy && (map[y][nx] === '#' || map[ny][x] === '#')) continue;
    const c = cost[y][x] + (dx && dy ? Math.SQRT2 : 1);
    if (c < cost[ny][nx] - 1e-9) { cost[ny][nx] = c; open.push([nx, ny]); }
  }
}
console.log(cost.map(r => r.map(c => (c === Infinity ? ' ##' : c.toFixed(0).padStart(3))).join('')).join('\n'));
const arrows: Record<string, string> = { '1,0': '>', '-1,0': '<', '0,1': 'v', '0,-1': '^', '1,1': '\\', '-1,-1': '\\', '1,-1': '/', '-1,1': '/' };
const dir = (x: number, y: number) => { let best = [0, 0], bc = cost[y][x]; for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1], [1, 1], [1, -1], [-1, 1], [-1, -1]]) { const nx = x + dx, ny = y + dy; if (nx < 0 || ny < 0 || nx >= W || ny >= H) continue; if (cost[ny][nx] < bc - 1e-9) { bc = cost[ny][nx]; best = [dx, dy]; } } return best; };
console.log(map.map((r, y) => [...r].map((ch, x) => (ch === '#' ? '#' : x === goal[0] && y === goal[1] ? 'G' : arrows[dir(x, y).join(',')] ?? '?')).join('')).join('\n'));
const agents = [[0, 0], [9, 8], [0, 8], [9, 0], [2, 2]];
const steps = agents.map(([ax, ay]) => { let x = ax, y = ay, n = 0; while ((x !== goal[0] || y !== goal[1]) && n < 50) { const [dx, dy] = dir(x, y); if (!dx && !dy) break; x += dx; y += dy; n++; } return `${ax},${ay}->${x},${y} in ${n}`; });
console.log(steps.join(' | '));
