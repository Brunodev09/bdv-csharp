// 2D arrays: creation, transpose, rotation, neighbors, flood counting
type Grid = number[][];
const mk = (w: number, h: number, f: (x: number, y: number) => number): Grid => Array.from({ length: h }, (_, y) => Array.from({ length: w }, (_, x) => f(x, y)));
const g = mk(4, 3, (x, y) => y * 4 + x);
const show = (m: Grid) => m.map(r => r.map(v => String(v).padStart(2)).join(' ')).join('\n');
console.log(show(g));
const transpose = (m: Grid) => m[0].map((_, x) => m.map(r => r[x]));
const rotate = (m: Grid) => transpose(m).map(r => r.reverse());
console.log(show(transpose(g)));
console.log(show(rotate(g)));
const map = ['#.##.', '#..#.', '##...', '...##'].map(r => [...r].map(c => (c === '#' ? 1 : 0)));
const H = map.length, W = map[0].length;
const nb = (x: number, y: number) => [[1, 0], [-1, 0], [0, 1], [0, -1]].map(([dx, dy]) => [x + dx, y + dy]).filter(([a, b]) => a >= 0 && b >= 0 && a < W && b < H);
const seen = map.map(r => r.map(() => false));
const sizes: number[] = [];
for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
  if (!map[y][x] || seen[y][x]) continue;
  let size = 0; const st = [[x, y]]; seen[y][x] = true;
  while (st.length) { const [cx, cy] = st.pop()!; size++; for (const [nx, ny] of nb(cx, cy)) if (map[ny][nx] && !seen[ny][nx]) { seen[ny][nx] = true; st.push([nx, ny]); } }
  sizes.push(size);
}
console.log(sizes.join(','), map.flat().filter(v => v).length);
const mul = (a: Grid, b: Grid) => a.map(r => b[0].map((_, j) => r.reduce((s, v, k) => s + v * b[k][j], 0)));
console.log(JSON.stringify(mul([[1, 2], [3, 4]], [[5, 6], [7, 8]])), JSON.stringify(mul([[1, 0, 2]], [[1], [2], [3]])));
