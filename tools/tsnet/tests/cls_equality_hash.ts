// value objects: equals/hashCode patterns, using string keys in Maps, Set of keys
class Coord {
  constructor(readonly x: number, readonly y: number) {}
  get key() { return `${this.x},${this.y}`; }
  equals(o: Coord) { return this.x === o.x && this.y === o.y; }
  hash() { return ((this.x * 73856093) ^ (this.y * 19349663)) >>> 0; }
  neighbors() { return [new Coord(this.x + 1, this.y), new Coord(this.x - 1, this.y), new Coord(this.x, this.y + 1), new Coord(this.x, this.y - 1)]; }
}
const a = new Coord(1, 2), b = new Coord(1, 2);
console.log(a === b, a.equals(b), a.key === b.key, a.hash(), new Coord(-3, 7).hash(), new Coord(0, 0).hash());
const objSet = new Set([a, b]);
const keySet = new Set([a.key, b.key]);
console.log(objSet.size, keySet.size);
const visited = new Map<string, Coord>();
let frontier = [new Coord(0, 0)];
for (let step = 0; step < 3; step++) {
  const next: Coord[] = [];
  for (const c of frontier) for (const n of c.neighbors()) if (!visited.has(n.key) && Math.abs(n.x) + Math.abs(n.y) <= 2) { visited.set(n.key, n); next.push(n); }
  frontier = next;
  console.log(step, visited.size, frontier.map(c => c.key).join(' '));
}
const buckets = new Map<number, Coord[]>();
for (const c of visited.values()) { const h = c.hash() % 5; (buckets.get(h) ?? buckets.set(h, []).get(h)!).push(c); }
console.log([...buckets.entries()].sort((x, y) => x[0] - y[0]).map(([h, cs]) => `${h}:${cs.length}`).join(' '));
