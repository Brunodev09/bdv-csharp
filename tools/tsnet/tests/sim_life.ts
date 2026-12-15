// Conway's game of life on a torus: glider + blinker + r-pentomino, population and hash per step
const W = 24, H = 16;
let grid: boolean[][] = Array.from({ length: H }, () => new Array<boolean>(W).fill(false));
const place = (cells: [number, number][], ox: number, oy: number) => { for (const [x, y] of cells) grid[oy + y][ox + x] = true; };
place([[1, 0], [2, 1], [0, 2], [1, 2], [2, 2]], 1, 1);
place([[0, 0], [1, 0], [2, 0]], 18, 3);
place([[1, 0], [2, 0], [0, 1], [1, 1], [1, 2]], 10, 8);
function step(g: boolean[][]): boolean[][] {
  return g.map((row, y) => row.map((alive, x) => {
    let n = 0;
    for (let dy = -1; dy <= 1; dy++) for (let dx = -1; dx <= 1; dx++) if ((dx || dy) && g[(y + dy + H) % H][(x + dx + W) % W]) n++;
    return n === 3 || (alive && n === 2);
  }));
}
const hash = (g: boolean[][]) => { let h = 17; for (const row of g) for (const c of row) h = (Math.imul(h, 31) + (c ? 1 : 0)) | 0; return h >>> 0; };
const pop = (g: boolean[][]) => g.reduce((s, r) => s + r.filter(Boolean).length, 0);
for (let gen = 0; gen <= 40; gen++) {
  if (gen % 5 === 0) console.log(gen, pop(grid), hash(grid).toString(16));
  grid = step(grid);
}
console.log(grid.map(r => r.map(c => (c ? '#' : '.')).join('')).join('\n'));
