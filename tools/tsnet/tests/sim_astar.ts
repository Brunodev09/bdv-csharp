// A* on a weighted grid with a binary heap and deterministic tie-breaking; prints path cost and expansions
const map = [
  '..........~~~.......',
  '.####.....~~~..###..',
  '.#..#..^^.~~~..#....',
  '.#..#..^^......#.##.',
  '....#.....~~~..#....',
  '.####.###.~~~..####.',
  '..........~~~.......',
];
const H = map.length, W = map[0].length;
const cost = (c: string) => (c === '.' ? 1 : c === '^' ? 5 : c === '~' ? 3 : Infinity);
type N = { x: number; y: number; g: number; f: number; seq: number };
class Heap { a: N[] = []; less(p: N, q: N) { return p.f < q.f || (p.f === q.f && (p.g > q.g || (p.g === q.g && p.seq < q.seq))); }
  push(n: N) { const a = this.a; a.push(n); let i = a.length - 1; while (i) { const p = (i - 1) >> 1; if (!this.less(a[i], a[p])) break; [a[i], a[p]] = [a[p], a[i]]; i = p; } }
  pop(): N { const a = this.a, top = a[0], last = a.pop()!; if (a.length) { a[0] = last; let i = 0; for (;;) { const l = 2 * i + 1, r = l + 1; let m = i; if (l < a.length && this.less(a[l], a[m])) m = l; if (r < a.length && this.less(a[r], a[m])) m = r; if (m === i) break; [a[i], a[m]] = [a[m], a[i]]; i = m; } } return top; }
  get size() { return this.a.length; } }
function astar(sx: number, sy: number, tx: number, ty: number) {
  const h = (x: number, y: number) => Math.abs(x - tx) + Math.abs(y - ty);
  const best = new Map<number, number>(), from = new Map<number, number>();
  const open = new Heap(); let seq = 0, expanded = 0;
  open.push({ x: sx, y: sy, g: 0, f: h(sx, sy), seq: seq++ }); best.set(sy * W + sx, 0);
  while (open.size) {
    const n = open.pop();
    if (n.g > (best.get(n.y * W + n.x) ?? Infinity)) continue;
    expanded++;
    if (n.x === tx && n.y === ty) { const path: string[] = []; for (let k: number | undefined = ty * W + tx; k !== undefined; k = from.get(k)) path.push(`${k % W},${(k / W) | 0}`); return { cost: n.g, expanded, path: path.reverse() }; }
    for (const [dx, dy] of [[1, 0], [0, 1], [-1, 0], [0, -1]]) {
      const x = n.x + dx, y = n.y + dy;
      if (x < 0 || y < 0 || x >= W || y >= H) continue;
      const g = n.g + cost(map[y][x]);
      if (!Number.isFinite(g) || g >= (best.get(y * W + x) ?? Infinity)) continue;
      best.set(y * W + x, g); from.set(y * W + x, n.y * W + n.x);
      open.push({ x, y, g, f: g + h(x, y), seq: seq++ });
    }
  }
  return null;
}
for (const [a, b, c, d] of [[0, 0, 19, 6], [2, 2, 17, 2], [0, 6, 19, 0], [7, 2, 8, 3], [2, 2, 2, 2]]) {
  const r = astar(a, b, c, d);
  console.log(`${a},${b}->${c},${d}`, r ? `cost=${r.cost} expanded=${r.expanded} len=${r.path.length} ${r.path.join(' ')}` : 'no path');
}
