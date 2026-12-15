// recursion: factorial, fib, ackermann, permutations, tree walk, mutual recursion, deep-ish recursion
const fact = (n: number): number => (n <= 1 ? 1 : n * fact(n - 1));
const fib = (n: number): number => (n < 2 ? n : fib(n - 1) + fib(n - 2));
function ack(m: number, n: number): number { return m === 0 ? n + 1 : n === 0 ? ack(m - 1, 1) : ack(m - 1, ack(m, n - 1)); }
console.log(fact(10), fact(20), fact(25), fib(20), ack(2, 3));
function perms(a: string[]): string[] { if (a.length <= 1) return [a.join('')]; return a.flatMap((x, i) => perms([...a.slice(0, i), ...a.slice(i + 1)]).map(p => x + p)); }
console.log(perms(['a', 'b', 'c']).join(), perms(['1', '2', '3', '4']).length);
interface Node { v: number; kids: Node[] }
const tree: Node = { v: 1, kids: [{ v: 2, kids: [{ v: 4, kids: [] }] }, { v: 3, kids: [{ v: 5, kids: [] }, { v: 6, kids: [{ v: 7, kids: [] }] }] }] };
const sum = (n: Node): number => n.v + n.kids.reduce((s, k) => s + sum(k), 0);
const depth = (n: Node): number => 1 + Math.max(0, ...n.kids.map(depth));
const flat = (n: Node): number[] => [n.v, ...n.kids.flatMap(flat)];
console.log(sum(tree), depth(tree), flat(tree).join());
const isEven = (n: number): boolean => (n === 0 ? true : isOdd(n - 1));
const isOdd = (n: number): boolean => (n === 0 ? false : isEven(n - 1));
console.log(isEven(10), isOdd(7), isEven(7));
function deep(n: number): number { return n === 0 ? 0 : 1 + deep(n - 1); }
console.log(deep(5000));
function hanoi(n: number, a: string, b: string, c: string, moves: string[]): string[] { if (n > 0) { hanoi(n - 1, a, c, b, moves); moves.push(a + c); hanoi(n - 1, b, a, c, moves); } return moves; }
console.log(hanoi(3, 'A', 'B', 'C', []).join(' '), hanoi(10, 'A', 'B', 'C', []).length);
const gcd = (a: number, b: number): number => (b === 0 ? a : gcd(b, a % b));
console.log(gcd(48, 18), gcd(17, 5), gcd(0, 9), gcd(1071, 462));
function flattenDeep(a: unknown[]): unknown[] { return a.reduce<unknown[]>((acc, x) => (Array.isArray(x) ? acc.concat(flattenDeep(x)) : acc.concat([x])), []); }
console.log(JSON.stringify(flattenDeep([1, [2, [3, [4, [5]]]], 6])));
