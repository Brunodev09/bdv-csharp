// weighted road graph: Dijkstra with Map adjacency, path reconstruction, travel-time table, closures of roads
const roads: [string, string, number][] = [['A', 'B', 7], ['A', 'C', 9], ['A', 'F', 14], ['B', 'C', 10], ['B', 'D', 15], ['C', 'D', 11], ['C', 'F', 2], ['D', 'E', 6], ['E', 'F', 9], ['F', 'G', 3.5], ['G', 'E', 1.25]];
const build = (closed: Set<string>) => { const g = new Map<string, [string, number][]>(); for (const [a, b, w] of roads) { if (closed.has(a + b)) continue; for (const [x, y] of [[a, b], [b, a]]) { if (!g.has(x)) g.set(x, []); g.get(x)!.push([y, w]); } } return g; };
function dijkstra(g: Map<string, [string, number][]>, src: string) {
  const dist = new Map<string, number>([[src, 0]]), prev = new Map<string, string>(), done = new Set<string>();
  while (true) {
    let u: string | undefined, best = Infinity;
    for (const [n, d] of dist) if (!done.has(n) && (d < best || (d === best && u !== undefined && n < u))) { best = d; u = n; }
    if (u === undefined) break;
    done.add(u);
    for (const [v, w] of g.get(u) ?? []) { const nd = best + w; if (nd < (dist.get(v) ?? Infinity)) { dist.set(v, nd); prev.set(v, u); } }
  }
  return { dist, prev };
}
const path = (prev: Map<string, string>, t: string) => { const p = [t]; while (prev.has(p[0])) p.unshift(prev.get(p[0])!); return p.join('>'); };
const nodes = [...new Set(roads.flatMap(([a, b]) => [a, b]))].sort();
for (const closed of [new Set<string>(), new Set(['CF', 'FG'])]) {
  const g = build(closed);
  const { dist, prev } = dijkstra(g, 'A');
  console.log(`closed=[${[...closed].join(',')}]`, nodes.map(n => `${n}:${dist.get(n) ?? '-'}(${path(prev, n)})`).join(' '));
}
const g = build(new Set());
console.log('    ' + nodes.join('     '));
for (const a of nodes) { const { dist } = dijkstra(g, a); console.log(a + ' ' + nodes.map(b => String(dist.get(b)).padStart(5)).join(' ')); }
