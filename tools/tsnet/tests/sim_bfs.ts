// BFS shortest paths on a grid maze, path reconstruction, distance map, unreachable cells
const maze = [
  '##########',
  '#S...#...#',
  '#.##.#.#.#',
  '#.#..#.#.#',
  '#.#.##.#.#',
  '#...#..#E#',
  '###.#.##.#',
  '#.....#..#',
  '#.###...##',
  '##########',
];
const H = maze.length, W = maze[0].length;
const find = (ch: string): [number, number] => { for (let y = 0; y < H; y++) { const x = maze[y].indexOf(ch); if (x >= 0) return [x, y]; } return [-1, -1]; };
const [sx, sy] = find('S'), [ex, ey] = find('E');
const dist: number[][] = maze.map(r => [...r].map(() => -1));
const prev = new Map<number, number>();
const q: [number, number][] = [[sx, sy]];
dist[sy][sx] = 0;
let head = 0;
while (head < q.length) {
  const [x, y] = q[head++];
  for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) {
    const nx = x + dx, ny = y + dy;
    if (maze[ny][nx] === '#' || dist[ny][nx] >= 0) continue;
    dist[ny][nx] = dist[y][x] + 1;
    prev.set(ny * W + nx, y * W + x);
    q.push([nx, ny]);
  }
}
console.log('dist to E', dist[ey][ex], 'visited', q.length);
const path: number[] = [];
for (let c: number | undefined = ey * W + ex; c !== undefined; c = prev.get(c)) path.push(c);
path.reverse();
console.log(path.map(c => `${c % W},${Math.floor(c / W)}`).join(' '));
const out = maze.map(r => [...r]);
for (const c of path.slice(1, -1)) out[Math.floor(c / W)][c % W] = '*';
console.log(out.map(r => r.join('')).join('\n'));
console.log(dist.map(r => r.map(d => (d < 0 ? ' .' : String(d % 100).padStart(2))).join('')).join('\n'));
