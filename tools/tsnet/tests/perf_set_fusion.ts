// Set has/add pairs (tsnet: `if (s.has(x)) continue; s.add(x);` and `if (!s.has(x)) { s.add(x); … }` take one lookup)
// — visit order, results and the set's insertion order must stay JS's, for numbers (incl. -0 / NaN), strings, objects.

// 1. dedup in a loop (continue / break / return forms)
const ids = [5, 3, 5, 1e9, -0, 0, NaN, NaN, 3, 2.5, 1e9, 7];
const seen = new Set<number>();
const firsts: number[] = [];
for (const id of ids) {
  if (seen.has(id)) continue;
  seen.add(id);
  firsts.push(id);
}
console.log(firsts.join(), seen.size, [...seen].join(), Object.is([...seen][4], 0));
function firstRepeat(xs: string[]): string {
  const s = new Set<string>();
  for (const x of xs) { if (s.has(x)) return x; s.add(x); }
  return '-';
}
console.log(firstRepeat(['a', 'b', 'c', 'b', 'a']), firstRepeat(['x', 'y']), firstRepeat([]));
const until: number[] = [];
const s2 = new Set<number>();
for (const v of [1, 2, 3, 2, 4]) { if (s2.has(v)) break; s2.add(v); until.push(v); }
console.log(until.join(), s2.size);

// 2. BFS with `if (!visited.has(n)) { visited.add(n); queue.push(n); }`
const edges = new Map<number, number[]>([[1, [2, 3]], [2, [4, 1]], [3, [4, 5]], [4, [1, 6]], [5, []], [6, [6, 2]]]);
const visited = new Set<number>([1]);
const queue = [1];
const order: number[] = [];
while (queue.length) {
  const n = queue.shift()!;
  order.push(n);
  for (const m of edges.get(n) ?? []) {
    if (!visited.has(m)) {
      visited.add(m);
      queue.push(m);
    }
  }
}
console.log(order.join(), [...visited].join());

// 3. object keys and a field-held set; the add result is not observed
class Reg {
  items = new Set<object>();
  hits = 0;
  note(o: object) { if (!this.items.has(o)) { this.items.add(o); this.hits++; } return this.hits; }
}
const r = new Reg(); const a = {}, b = {};
console.log(r.note(a), r.note(b), r.note(a), r.items.size);
// a pair that must not fuse: the key changes in between
const s3 = new Set<number>();
let k = 1;
if (!s3.has(k)) { k = 2; s3.add(k); }
console.log([...s3].join());
