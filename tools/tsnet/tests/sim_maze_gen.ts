// recursive-backtracker maze generation with an explicit stack and seeded RNG, then dead-end counting
const W = 12, H = 7;
let seed = 8675309;
const rnd = (n: number) => { seed = (seed * 1103515245 + 12345) & 0x7fffffff; return (seed >>> 16) % n; };
const walls = Array.from({ length: H }, () => Array.from({ length: W }, () => ({ n: true, e: true, s: true, w: true })));
const seen = Array.from({ length: H }, () => new Array<boolean>(W).fill(false));
const stack: [number, number][] = [[0, 0]];
seen[0][0] = true;
let carved = 0;
while (stack.length) {
  const [x, y] = stack[stack.length - 1];
  const opts = ([[0, -1, 'n', 's'], [1, 0, 'e', 'w'], [0, 1, 's', 'n'], [-1, 0, 'w', 'e']] as const).filter(([dx, dy]) => { const nx = x + dx, ny = y + dy; return nx >= 0 && ny >= 0 && nx < W && ny < H && !seen[ny][nx]; });
  if (!opts.length) { stack.pop(); continue; }
  const [dx, dy, d, od] = opts[rnd(opts.length)];
  walls[y][x][d] = false; walls[y + dy][x + dx][od] = false; seen[y + dy][x + dx] = true; carved++;
  stack.push([x + dx, y + dy]);
}
const lines: string[] = ['+' + '--+'.repeat(W)];
for (let y = 0; y < H; y++) {
  let row = '|', below = '+';
  for (let x = 0; x < W; x++) { row += '  ' + (walls[y][x].e ? '|' : ' '); below += (walls[y][x].s ? '--' : '  ') + '+'; }
  lines.push(row, below);
}
console.log(lines.join('\n'));
let deadEnds = 0;
for (const row of walls) for (const c of row) if ([c.n, c.e, c.s, c.w].filter(Boolean).length === 3) deadEnds++;
console.log('carved', carved, 'deadEnds', deadEnds);
