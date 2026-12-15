// WeakMap / WeakSet basic usage as side tables
class Node { constructor(public name: string) {} }
const meta = new WeakMap<Node, { visits: number }>();
const marked = new WeakSet<Node>();
const nodes = [new Node('a'), new Node('b'), new Node('c')];
for (const n of [...nodes, nodes[0], nodes[2], nodes[0]]) {
  const e = meta.get(n);
  if (e) e.visits++; else meta.set(n, { visits: 1 });
  if (n.name !== 'b') marked.add(n);
}
console.log(nodes.map(n => `${n.name}:${meta.get(n)?.visits}:${marked.has(n)}`).join(' '));
console.log(meta.has(new Node('a')), meta.delete(nodes[1]), meta.has(nodes[1]), marked.delete(nodes[0]), marked.has(nodes[0]));
