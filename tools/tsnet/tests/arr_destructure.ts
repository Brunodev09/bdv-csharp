// array destructuring with defaults, rest, skips, swaps, nested
const [a, b = 5, , d = 'dflt', ...rest] = [1, undefined, 3, null, 5, 6, 7];
console.log(a, b, d, JSON.stringify(rest));
const [x = 1, y = x * 2, z = x + y] = [];
console.log(x, y, z);
let p = 1, q = 2, r = 3;
[p, q, r] = [r, p, q];
console.log(p, q, r);
const [[n1, n2], [n3, [n4 = 'deep']]] = [[1, 2], [3, []]] as [[number, number], [number, string[]]];
console.log(n1, n2, n3, n4);
const [first, ...others] = 'hello';
console.log(first, others.join('|'));
const [m1, m2] = new Map([['k1', 1], ['k2', 2]]);
console.log(JSON.stringify(m1), JSON.stringify(m2));
const [s1, s2] = new Set([9, 8]);
console.log(s1, s2);   // (a missing number element reads NaN, not undefined: documented deviation)
function f([u, v]: [number, number] = [7, 8], ...[w = 0, ...ws]: number[]) { return `${u},${v},${w},${ws.length}`; }
console.log(f(), f([1, 2]), f([1, 2], 3, 4, 5));
const pts: [number, number][] = [[1, 2], [3, 4], [5, 6]];
let sx = 0, sy = 0;
for (const [px, py] of pts) { sx += px; sy += py; }
console.log(sx, sy, pts.map(([px, py]) => px * py).join());
const [, , third = 'none'] = [1, 2];
const [only] = [undefined, 2];
console.log(third, only, JSON.stringify([...[1, 2], ...[], ...'ab']));
let cnt = 0;
const gen = () => { cnt++; return 'g'; };
const [k1 = gen(), k2 = gen()] = ['set'];
console.log(k1, k2, cnt);
