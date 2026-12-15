// quadtree spatial index: insert points, range queries, compare with brute force, depth stats
interface Pt { id: number; x: number; y: number }
class QuadTree {
  pts: Pt[] = []; kids: QuadTree[] | null = null;
  constructor(public x: number, public y: number, public w: number, public h: number, public depth = 0) {}
  insert(p: Pt): boolean {
    if (p.x < this.x || p.y < this.y || p.x >= this.x + this.w || p.y >= this.y + this.h) return false;
    if (!this.kids && (this.pts.length < 4 || this.depth >= 6)) { this.pts.push(p); return true; }
    if (!this.kids) { const hw = this.w / 2, hh = this.h / 2, d = this.depth + 1; this.kids = [new QuadTree(this.x, this.y, hw, hh, d), new QuadTree(this.x + hw, this.y, hw, hh, d), new QuadTree(this.x, this.y + hh, hw, hh, d), new QuadTree(this.x + hw, this.y + hh, hw, hh, d)]; for (const q of this.pts) this.kids.some(k => k.insert(q)); this.pts = []; }
    return this.kids.some(k => k.insert(p));
  }
  query(x: number, y: number, w: number, h: number, out: Pt[] = [], stats = { visited: 0 }): Pt[] {
    if (x >= this.x + this.w || y >= this.y + this.h || x + w <= this.x || y + h <= this.y) return out;
    stats.visited++;
    for (const p of this.pts) if (p.x >= x && p.y >= y && p.x < x + w && p.y < y + h) out.push(p);
    this.kids?.forEach(k => k.query(x, y, w, h, out, stats));
    return out;
  }
  stats(): { nodes: number; maxDepth: number; leaves: number } { if (!this.kids) return { nodes: 1, maxDepth: this.depth, leaves: 1 }; const s = this.kids.map(k => k.stats()); return { nodes: 1 + s.reduce((a, b) => a + b.nodes, 0), maxDepth: Math.max(...s.map(t => t.maxDepth)), leaves: s.reduce((a, b) => a + b.leaves, 0) }; }
}
let seed = 9;
const rnd = () => { seed = (seed * 1664525 + 1013904223) % 4294967296; return seed / 4294967296; };
const pts: Pt[] = Array.from({ length: 300 }, (_, id) => ({ id, x: Math.floor(rnd() * 1000), y: Math.floor(rnd() * 1000) }));
for (let i = 0; i < 20; i++) pts.push({ id: 300 + i, x: 500 + i, y: 500 });
const qt = new QuadTree(0, 0, 1000, 1000);
console.log('inserted', pts.filter(p => qt.insert(p)).length, JSON.stringify(qt.stats()));
for (const [x, y, w, h] of [[0, 0, 100, 100], [450, 450, 100, 100], [900, 0, 100, 1000], [0, 0, 1000, 1000], [510, 500, 5, 1]]) {
  const st = { visited: 0 };
  const found = qt.query(x, y, w, h, [], st).map(p => p.id).sort((a, b) => a - b);
  const brute = pts.filter(p => p.x >= x && p.y >= y && p.x < x + w && p.y < y + h).map(p => p.id).sort((a, b) => a - b);
  console.log(x, y, w, h, found.length, found.join() === brute.join(), st.visited, found.slice(0, 6).join());
}
