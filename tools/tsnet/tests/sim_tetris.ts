// falling-block grid: drop pieces deterministically, rotate, clear lines, score
const W = 10, H = 16;
const board: number[][] = Array.from({ length: H }, () => new Array<number>(W).fill(0));
const SHAPES: Record<string, [number, number][]> = { I: [[0, 0], [1, 0], [2, 0], [3, 0]], O: [[0, 0], [1, 0], [0, 1], [1, 1]], T: [[0, 0], [1, 0], [2, 0], [1, 1]], L: [[0, 0], [0, 1], [0, 2], [1, 2]], S: [[1, 0], [2, 0], [0, 1], [1, 1]] };
const rotate = (cells: [number, number][], times: number) => { let c = cells; for (let i = 0; i < times; i++) { c = c.map(([x, y]) => [-y, x] as [number, number]); const mx = Math.min(...c.map(p => p[0])), my = Math.min(...c.map(p => p[1])); c = c.map(([x, y]) => [x - mx, y - my] as [number, number]); } return c; };
const fits = (c: [number, number][], ox: number, oy: number) => c.every(([x, y]) => x + ox >= 0 && x + ox < W && y + oy < H && (y + oy < 0 || board[y + oy][x + ox] === 0));
let score = 0, lines = 0, seed = 5;
const next = () => { seed = (seed * 1103515245 + 12345) % 2147483648; return seed; };
const keys = Object.keys(SHAPES);
for (let n = 0; n < 40; n++) {
  const k = keys[next() % keys.length];
  const cells = rotate(SHAPES[k], next() % 4);
  const width = Math.max(...cells.map(p => p[0])) + 1;
  let best = { x: 0, y: -1, holes: Infinity };
  for (let x = 0; x + width <= W; x++) {
    let y = -4; while (fits(cells, x, y + 1)) y++;
    if (!fits(cells, x, y)) continue;
    const holes = y * -1 + cells.reduce((s, [cx, cy]) => s + (cy + y + 1 < H && board[cy + y + 1][cx + x] === 0 && !cells.some(([a, b]) => a === cx && b === cy + 1) ? 1 : 0), 0) * 10;
    if (holes < best.holes) best = { x, y, holes };
  }
  if (best.y < 0) { console.log('game over at piece', n); break; }
  for (const [x, y] of cells) board[y + best.y][x + best.x] = n % 9 + 1;
  let cleared = 0;
  for (let y = H - 1; y >= 0; y--) if (board[y].every(v => v)) { board.splice(y, 1); board.unshift(new Array<number>(W).fill(0)); cleared++; y++; }
  lines += cleared; score += [0, 100, 300, 500, 800][cleared];
  if (n % 10 === 9) console.log(`piece ${n + 1} ${k} lines=${lines} score=${score}`);
}
console.log(board.map(r => r.map(v => (v ? String(v) : '.')).join('')).join('\n'));
