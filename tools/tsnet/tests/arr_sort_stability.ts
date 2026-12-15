// sort stability with many equal keys for several sizes
interface Item { k: number; id: number; }
for (const n of [5, 7, 8, 11, 20, 23, 100]) {
  const items: Item[] = Array.from({ length: n }, (_, i) => ({ k: (i * 7) % 3, id: i }));
  let calls = 0;
  const s = items.slice().sort((a, b) => { calls++; return a.k - b.k; });
  console.log(n, 'calls=' + calls, s.map(x => `${x.k}:${x.id}`).join(' '));
  const d = items.slice().sort((a, b) => b.k - a.k);
  console.log(n, 'desc', d.map(x => x.id).join(','));
}
const people = [
  { name: 'Ann', age: 30 }, { name: 'Bob', age: 25 }, { name: 'Cid', age: 30 }, { name: 'Dee', age: 25 },
  { name: 'Eve', age: 35 }, { name: 'Fay', age: 30 }, { name: 'Gus', age: 25 }, { name: 'Hal', age: 35 },
];
console.log(people.slice().sort((a, b) => a.age - b.age).map(p => p.name).join(' '));
console.log(people.slice().sort((a, b) => b.age - a.age || a.name.localeCompare(b.name)).map(p => p.name).join(' '));
console.log(people.slice().sort((a, b) => (a.name > b.name ? -1 : 1)).map(p => p.name).join(' '));
const byScore = Array.from({ length: 50 }, (_, i) => ({ s: Math.floor(i / 10), i }));
byScore.reverse();
byScore.sort((a, b) => a.s - b.s);
console.log(byScore.map(x => x.i).join(','));
