// Set operations and patterns: dedupe preserving first occurrence, visited sets, toggles
const tags = ['x', 'y', 'x', 'z', 'y', 'w'];
console.log([...new Set(tags)].join(), new Set(tags).size, Array.from(new Set(tags)).reverse().join());
const sel = new Set<number>();
const toggle = (n: number) => (sel.has(n) ? sel.delete(n) : sel.add(n), sel.size);
console.log([1, 2, 3, 2, 4, 1, 5].map(toggle).join(), [...sel].join());
const seen = new Set<string>();
const dupes: string[] = [];
for (const w of 'a b c a d b e a'.split(' ')) { if (seen.has(w)) dupes.push(w); seen.add(w); }
console.log(dupes.join(), seen.size);
const isSubset = <T,>(a: Set<T>, b: Set<T>) => [...a].every(x => b.has(x));
console.log(isSubset(new Set([1, 2]), new Set([1, 2, 3])), isSubset(new Set([1, 4]), new Set([1, 2, 3])), isSubset(new Set(), new Set([1])));
const symDiff = <T,>(a: Set<T>, b: Set<T>) => new Set([...a, ...b].filter(x => !(a.has(x) && b.has(x))));
console.log([...symDiff(new Set([1, 2, 3]), new Set([2, 3, 4]))].join());
const sets = [new Set([1, 2, 3]), new Set([2, 3]), new Set([3, 2, 9])];
const common = sets.reduce((acc, s) => new Set([...acc].filter(x => s.has(x))));
console.log([...common].join());
const occupied = new Set<string>();
const place = (x: number, y: number) => { const k = `${x}:${y}`; if (occupied.has(k)) return false; occupied.add(k); return true; };
console.log([place(0, 0), place(1, 0), place(0, 0), place(-0, 0), place(0.5, 0)].join(), occupied.size, [...occupied].join(' '));
