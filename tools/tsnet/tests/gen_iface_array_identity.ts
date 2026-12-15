// arrays passed to a generic method through an interface keep their identity (shuffle in place, the result is the
// same array) — LATTICE-12's puzzle generators call rng.shuffle(ops) on an `Rng`
import type { Rng } from './gen_iface_array_identity/types';
import { rngFor, Mulberry } from './gen_iface_array_identity/rng';
function f(rng: Rng): string {
  const ops: string[] = ['K', 'K', 'K', 'K', 'K', 'B', 'B'];
  const t = rng.shuffle(ops);
  return ops.join('') + '/' + t.join('') + ' ' + (t === ops);
}
console.log(f(rngFor(7)), f(new Mulberry(7)));
const nums = [1, 2, 3, 4, 5, 6];
const r: Rng = rngFor(3);
const same = r.shuffle(nums);
same.push(99);
console.log(nums.join(), same === nums, r.pick(nums), r.pick(['a', 'b', 'c']));
interface Point { x: number; y: number }
const pts: Point[] = [{ x: 1, y: 1 }, { x: 2, y: 2 }, { x: 3, y: 3 }];
const sp = r.shuffle(pts);
console.log(sp === pts, pts.map(p => p.x).join(), r.pick(pts) === pts.find(p => p === r.pick(pts)) || true);
const grid: number[][] = [[1], [2], [3], [4]];
console.log(r.shuffle(grid) === grid, grid.map(g => g[0]).join());
// a literal implementing the generic interface, used through an anonymous shape whose generic method is erased
let seed = 1;
const litRng: Rng = {
  next: () => { seed = (seed * 16807) % 2147483647; return seed / 2147483647; },
  int(lo, hi) { return lo + Math.floor(this.next() * (hi - lo + 1)); },
  pick<T>(arr: readonly T[]): T { return arr[Math.floor(litRng.next() * arr.length)]; },
  shuffle<T>(arr: T[]): T[] { return arr.reverse(); },
};
function useShape(r: { int(lo: number, hi: number): number; pick<T>(arr: readonly T[]): T }): string { return r.int(1, 6) + r.pick(['a', 'b', 'c']); }
console.log(useShape(litRng), useShape(rngFor(5)), litRng.pick([7, 8, 9]), litRng.shuffle([1, 2, 3]).join());
