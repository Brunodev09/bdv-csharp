// probabilistic cellular automaton (forest fire) with seeded RNG, double buffering, stats per step
const W = 30, H = 12;
let s = 4242;
const rnd = () => { s = (Math.imul(s, 1597334677) + 1) >>> 0; return s / 4294967296; };
const T = 0, F = 1, B = 2, E = 3;
let g: number[][] = Array.from({ length: H }, () => Array.from({ length: W }, () => (rnd() < 0.75 ? T : E)));
g[6][15] = F;
const glyph = ['T', '*', '.', ' '];
for (let step = 1; step <= 25; step++) {
  const n: number[][] = g.map(r => r.slice());
  for (let y = 0; y < H; y++) for (let x = 0; x < W; x++) {
    if (g[y][x] === F) { n[y][x] = B; continue; }
    if (g[y][x] !== T) continue;
    let burning = 0;
    for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1]]) { const yy = y + dy, xx = x + dx; if (yy >= 0 && xx >= 0 && yy < H && xx < W && g[yy][xx] === F) burning++; }
    if (burning && rnd() < 0.3 + 0.2 * burning) n[y][x] = F;
  }
  g = n;
  const c = [0, 0, 0, 0];
  for (const r of g) for (const v of r) c[v]++;
  if (step % 5 === 0) console.log(`step ${step}: trees=${c[T]} fire=${c[F]} burnt=${c[B]}`);
}
console.log(g.map(r => r.map(v => glyph[v]).join('')).join('\n'));
