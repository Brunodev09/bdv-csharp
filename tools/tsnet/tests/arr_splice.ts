// splice variants, slice negatives, concat
const show = (a: unknown[]) => JSON.stringify(a);
const mk = () => [0, 1, 2, 3, 4, 5, 6, 7];
const cases: [number, number?, ...number[]][] = [[2], [2, 0], [2, 2], [-2], [-2, 1], [-100, 2], [100, 2], [3, -1], [3, 100], [0, 0, 9, 9], [8, 0, 9], [-1, 0, 9], [1, 3, 7, 7, 7, 7], [NaN, 2], [2.7, 1.9]];
for (const c of cases) {
  const a = mk();
  const [start, del, ...ins] = c;
  const removed = del === undefined ? a.splice(start) : a.splice(start, del, ...ins);
  console.log(JSON.stringify(c), show(removed), show(a));
}
const a = mk();
console.log(show(a.slice(-3)), show(a.slice(2, -2)), show(a.slice(-2, -5)), show(a.slice(5, 2)), show(a.slice(-100)), show(a.slice(100)), show(a.slice(1.5, 3.5)));
console.log(show(([1] as (number | number[])[]).concat([2, 3], 4, [[5]])), show([].concat()), show(a.concat().reverse()), a.join(''));
const q = [1, 2, 3, 4, 5, 6];
for (let i = q.length - 1; i >= 0; i--) if (q[i] % 2 === 0) q.splice(i, 1);
console.log(show(q));
const ins = [1, 5];
ins.splice(1, 0, 2, 3, 4);
console.log(show(ins), ins.length);
